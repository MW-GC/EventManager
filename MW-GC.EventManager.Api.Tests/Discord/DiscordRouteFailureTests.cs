using System.Text.Json;
using Azure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.API.Validation;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// The Discord routes (#304) answer a failure through the shared failure mapping every other route uses
/// (<c>docs/api-validation.md</c>, "Failures after validation"): a storage conflict or failed precondition is 409, an
/// item too large to store is 413, an outage is 503, anything else is 500. Each failure here carries the bot token in
/// its message, so every row also proves that neither the answer nor the log line holds it.
/// </summary>
[TestClass]
public sealed class DiscordRouteFailureTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // What a token store or a proxy that echoes the request might put in its exception.
    private static readonly string Echo = $"Secret write failed for value '{Token}'.";

    private readonly DiscordHarness h = new();

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static readonly string[] Routes = ["PutDiscordToken", "DeleteDiscordToken", "GetDiscordSettings", "PutDiscordSettings", "CheckDiscordConnection"];

    private static readonly (string Kind, int Status, string Message)[] Kinds =
    [
        ("conflict409", 409, RouteFailures.ConflictMessage),
        ("precondition412", 409, RouteFailures.ConflictMessage),
        ("status413", 413, RouteFailures.TooLargeMessage),
        ("entityTooLarge", 413, RouteFailures.TooLargeMessage),
        ("storage503", 503, RouteFailures.UnavailableMessage),
        ("transport", 503, RouteFailures.UnavailableMessage),
        ("status0", 503, RouteFailures.UnavailableMessage),
        ("unexpected", 500, RouteFailures.UnexpectedMessage),
    ];

    public static IEnumerable<object[]> Failures =>
        from route in Routes from kind in Kinds select new object[] { route, kind.Kind, kind.Status, kind.Message };

    private static Exception Make(string kind) => kind switch
    {
        "conflict409" => new RequestFailedException(409, Echo, "Conflict", null),
        "precondition412" => new RequestFailedException(412, Echo, "ConditionNotMet", null),
        "status413" => new RequestFailedException(413, Echo, "RequestEntityTooLarge", null),
        "entityTooLarge" => new RequestFailedException(400, Echo, "EntityTooLarge", null),
        "storage503" => new RequestFailedException(503, Echo, "ServerBusy", null),
        "transport" => new HttpRequestException(Echo),
        "status0" => new RequestFailedException(0, Echo),
        "unexpected" => new InvalidOperationException(Echo),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    // The token routes and the settings read fail in the token store; the settings save and the check fail in the
    // settings table (the check reads the token store through its own step, which never throws).
    private async Task<(IActionResult Result, HttpRequest Request)> FailAsync(string route, Exception error)
    {
        h.Tokens.Token = Token;
        h.Discord.AllGood();
        switch (route)
        {
            case "PutDiscordToken":
            case "DeleteDiscordToken":
            case "GetDiscordSettings":
                h.Tokens.Failure = error;
                break;
            case "PutDiscordSettings":
                h.Table.Setup(t => t.AddEntityAsync(It.IsAny<DiscordSettingsEntity>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
                break;
            case "CheckDiscordConnection":
                h.Table.Setup(t => t.GetEntityAsync<DiscordSettingsEntity>(It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ThrowsAsync(error);
                break;
        }

        var req = route switch
        {
            "PutDiscordToken" => TestRequests.Json(new { token = Token }),
            "PutDiscordSettings" => TestRequests.Json(new { guildId = Guild, pollChannelId = Poll }),
            _ => TestRequests.Empty(),
        };
        var result = route switch
        {
            "PutDiscordToken" => await h.Api.PutToken(req, Ct),
            "DeleteDiscordToken" => await h.Api.DeleteToken(req, Ct),
            "GetDiscordSettings" => await h.Api.GetSettings(req, Ct),
            "PutDiscordSettings" => await h.Api.PutSettings(req, Ct),
            _ => await h.Api.Check(req, Ct),
        };
        return (result, req);
    }

    // Everything a route hands back: the status, the body as the host would write it, and every response header.
    private static string Everything(IActionResult result, HttpRequest req)
    {
        var body = result is ObjectResult { Value: { } value } ? JsonSerializer.Serialize(value, value.GetType(), Web) : "";
        var headers = string.Join("\n", req.HttpContext.Response.Headers.Select(x => $"{x.Key}: {x.Value}"));
        return $"{ApiResults.Status(result)}\n{body}\n{headers}";
    }

    [TestMethod]
    [DynamicData(nameof(Failures))]
    public async Task AFailureOnADiscordRoute_IsMappedLikeEveryOtherRoute_AndNeitherTheAnswerNorTheLogCarriesTheToken(
        string route, string kind, int status, string message)
    {
        var error = Make(kind);

        var (result, req) = await FailAsync(route, error);

        Assert.AreEqual((status, message), (ApiResults.Status(result), ApiResults.Message(result)));
        Assert.DoesNotContain(Token, Everything(result, req));
        var entry = Assert.ContainsSingle(h.Log.Entries);
        Assert.AreEqual(status is 409 or 413 ? LogLevel.Warning : LogLevel.Error, entry.Level);
        Assert.IsNull(entry.Exception, "no exception object (with its message) reaches the log");
        StringAssert.Contains(entry.Message, $"{route} failed ({error.GetType().Name}");
        Assert.DoesNotContain(Token, h.Logged());
    }

    [TestMethod]
    public async Task ATooLargeStoredValue_Is413WithItsOwnMessage_AndIsLoggedAsAWarningWithoutTheException()
    {
        h.Table.Setup(t => t.AddEntityAsync(It.IsAny<DiscordSettingsEntity>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StoredValueTooLargeException("GuildId"));

        var result = await h.Api.PutSettings(TestRequests.Json(new { guildId = Guild }), Ct);

        Assert.AreEqual((413, "GuildId is too large to store."), (ApiResults.Status(result), ApiResults.Message(result)));
        var entry = Assert.ContainsSingle(h.Log.Entries);
        Assert.AreEqual((LogLevel.Warning, (Exception?)null), (entry.Level, entry.Exception));
        StringAssert.Contains(entry.Message, "PutDiscordSettings failed (StoredValueTooLargeException");
    }

    [TestMethod]
    public async Task TheCallersOwnCancellation_IsRethrown_NotAnsweredOrLogged()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        h.Tokens.Failure = new OperationCanceledException(cancelled.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(() => h.Api.PutToken(TestRequests.Json(new { token = Token }), cancelled.Token));
        Assert.IsEmpty(h.Log.Entries);
    }
}
