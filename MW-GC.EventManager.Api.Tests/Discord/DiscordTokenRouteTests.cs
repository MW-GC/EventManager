using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// <c>PUT</c> and <c>DELETE api/discord/token</c> (#304), and the rule that the token never leaves the API: no response
/// body or header of any Discord route carries it, and no log line does, also when the token store fails with an
/// exception whose text holds the token.
/// </summary>
[TestClass]
public sealed class DiscordTokenRouteTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly DiscordHarness h = new();

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static HttpRequest TokenBody(string? token) => TestRequests.Json(new { token });

    // Everything a route hands back: the status, the body as the host would write it, and every response header.
    private static string Everything(IActionResult result, HttpRequest req)
    {
        var body = result is ObjectResult { Value: { } value } ? JsonSerializer.Serialize(value, value.GetType(), Web) : "";
        var headers = string.Join("\n", req.HttpContext.Response.Headers.Select(x => $"{x.Key}: {x.Value}"));
        return $"{ApiResults.Status(result)}\n{body}\n{headers}";
    }

    [TestMethod]
    public async Task SavingAToken_StoresItTrimmed_AndAnswers204WithNoBody()
    {
        var req = TokenBody($"  {Token}  ");

        var result = await h.Api.PutToken(req, Ct);

        Assert.IsInstanceOfType<NoContentResult>(result);
        Assert.AreEqual(Token, h.Tokens.Token);
        Assert.DoesNotContain(Token, Everything(result, req));
    }

    [TestMethod]
    [DataRow(null, BotToken.EmptyMessage, DisplayName = "missing")]
    [DataRow("   ", BotToken.EmptyMessage, DisplayName = "blank")]
    [DataRow("abc def", BotToken.MalformedMessage, DisplayName = "a space inside")]
    [DataRow("abc\r\nX-Evil: 1", BotToken.MalformedMessage, DisplayName = "a line break")]
    [DataRow("abc/def", BotToken.MalformedMessage, DisplayName = "a slash")]
    public async Task ATokenThatCannotBeSent_Is400_AndNothingIsStored(string? token, string message)
    {
        var result = await h.Api.PutToken(TokenBody(token), Ct);

        Assert.AreEqual((StatusCodes.Status400BadRequest, message), (ApiResults.Status(result), ApiResults.Message(result)));
        Assert.IsNull(h.Tokens.Token);
    }

    [TestMethod]
    public void TheTokenRule_AcceptsUpTo200Characters()
    {
        Assert.IsNull(BotToken.Message(new string('a', 200)));
        Assert.AreEqual(BotToken.MalformedMessage, BotToken.Message(new string('a', 201)));
    }

    [TestMethod]
    public async Task ClearingTheToken_RemovesIt_AndAnswers204_AlsoWhenNoneIsStored()
    {
        h.Tokens.Token = Token;

        Assert.IsInstanceOfType<NoContentResult>(await h.Api.DeleteToken(TestRequests.Empty(), Ct));
        Assert.IsNull(h.Tokens.Token);
        Assert.IsInstanceOfType<NoContentResult>(await h.Api.DeleteToken(TestRequests.Empty(), Ct));
    }

    [TestMethod]
    public async Task NoDiscordRoute_EverAnswersWithTheToken()
    {
        h.Seed();
        h.Discord.AllGood();
        var answers = new List<string>();
        async Task Run(Func<HttpRequest, Task<IActionResult>> route, HttpRequest req) => answers.Add(Everything(await route(req), req));

        await Run(r => h.Api.PutToken(r, Ct), TokenBody(Token));
        await Run(r => h.Api.GetSettings(r, Ct), TestRequests.Empty());
        await Run(r => h.Api.PutSettings(r, Ct), TestRequests.Json(new { guildId = Guild, pollChannelId = Poll }));
        await Run(r => h.Api.Check(r, Ct), TestRequests.Empty());
        await Run(r => h.Api.DeleteToken(r, Ct), TestRequests.Empty());

        Assert.AreEqual(Token, h.Discord.Requests.Select(r => r.Authorization).Distinct().Single()?["Bot ".Length..], "the check did run with the token");
        Assert.IsEmpty(answers.Where(a => a.Contains(Token, StringComparison.Ordinal)).ToList());
        Assert.DoesNotContain(Token, h.Logged());
    }

    [TestMethod]
    public async Task TheSettingsRead_SaysOnlyThatATokenIsSet()
    {
        h.Tokens.Token = Token;
        var req = TestRequests.Empty();

        var result = await h.Api.GetSettings(req, Ct);

        Assert.AreEqual(DiscordTokenStatus.Set, ApiResults.Value<DiscordSettings>(result).TokenStatus);
        StringAssert.Contains(Everything(result, req), "\"tokenStatus\":\"Set\"");
        Assert.DoesNotContain(Token, Everything(result, req));
    }

    [TestMethod]
    public async Task AFailingTokenStore_Is500OnEveryRoute_AndNeitherTheResponseNorTheLogCarriesTheToken()
    {
        h.Tokens.Token = Token;
        h.Discord.AllGood();
        h.Seed();
        // A store whose exception text carries the token (a badly written vault client, a proxy echoing the request).
        h.Tokens.Failure = new InvalidOperationException($"Secret write failed for value '{Token}'.");
        var answers = new List<string>();
        async Task Run(Func<HttpRequest, Task<IActionResult>> route, HttpRequest req) => answers.Add(Everything(await route(req), req));

        await Run(r => h.Api.PutToken(r, Ct), TokenBody(Token));
        await Run(r => h.Api.DeleteToken(r, Ct), TestRequests.Empty());
        await Run(r => h.Api.GetSettings(r, Ct), TestRequests.Empty());
        await Run(r => h.Api.Check(r, Ct), TestRequests.Empty());

        CollectionAssert.AreEqual(new[] { "500", "500", "500", "200" }, answers.Select(a => a.Split('\n')[0]).ToList());
        Assert.IsEmpty(answers.Where(a => a.Contains(Token, StringComparison.Ordinal)).ToList());
        Assert.IsNotEmpty(h.Log.Entries, "the failures are logged");
        Assert.DoesNotContain(Token, h.Logged());
        Assert.IsTrue(h.Log.Entries.All(e => e.Exception is null), "no exception object (with its message) reaches the log");
        StringAssert.Contains(h.Logged(), "PutDiscordToken failed (InvalidOperationException");
    }
}
