using System.Net;
using System.Net.Http.Headers;
using MW_GC.EventManager.API.Discord;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// <see cref="DiscordClient"/> against a fake Discord (#304): the headers every request carries, the one retry on a
/// 429 after the wait Discord asks for, and how each failure status maps. No test sleeps or reaches the network.
/// </summary>
[TestClass]
public sealed class DiscordClientTests
{
    private readonly FakeDiscord discord = new();
    private readonly MemoryTokenStore tokens = new() { Token = Token };
    private readonly List<TimeSpan> delays = [];

    private DiscordClient Client() => DiscordHarness.NewClient(discord, tokens, delays);

    private CancellationToken Ct => TestContext.CancellationToken;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task EveryRequest_CarriesTheBotTokenInTheAuthorizationHeader_AndTheBotUserAgent_AndNoTokenInTheUrl()
    {
        discord.Json("users/@me", new { id = Bot, username = "EventBot" });

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.IsTrue(result.Ok);
        Assert.AreEqual("EventBot", result.Value!.Username);
        var request = Assert.ContainsSingle(discord.Requests);
        Assert.AreEqual($"Bot {Token}", request.Authorization);
        Assert.AreEqual("DiscordBot (https://github.com/MW-GC/EventManager, 1.0)", request.UserAgent);
        Assert.AreEqual("https://discord.com/api/v10/users/@me", request.Uri.ToString());
        Assert.AreEqual(HttpMethod.Get, request.Method);
    }

    [TestMethod]
    public async Task GuildAndChannelReads_GoToTheirV10Paths()
    {
        discord.AllGood();
        var client = Client();

        Assert.AreEqual("Game Club", (await client.GetGuildAsync(Guild, Ct)).Value!.Name);
        var channel = (await client.GetChannelAsync(Poll, Ct)).Value!;
        Assert.AreEqual(("votes", Guild), (channel.Name, channel.GuildId));
        Assert.AreEqual(Bits.ManageEvents, (await client.GetGuildPermissionsAsync(Guild, Bot, Ct)).Value!.Bits);
        Assert.AreEqual(Bits.AllChannel, (await client.GetChannelPermissionsAsync(Announcement, Bot, Ct)).Value!.Bits);

        CollectionAssert.AreEqual(new[]
        {
            $"/api/v10/guilds/{Guild}", $"/api/v10/channels/{Poll}", $"/api/v10/guilds/{Guild}/permissions/member/{Bot}",
            $"/api/v10/channels/{Announcement}/permissions/member/{Bot}",
        }, discord.Requests.Select(r => r.Uri.AbsolutePath).ToList());
    }

    [TestMethod]
    public async Task AnIdThatIsNotASnowflake_IsNotFound_AndNothingIsSent()
    {
        var result = await Client().GetChannelAsync("../users/@me", Ct);

        Assert.AreEqual(DiscordFailure.NotFound, result.Failure);
        Assert.IsEmpty(discord.Requests);
    }

    [TestMethod]
    public async Task NoToken_IsTokenMissing_AndNothingIsSent()
    {
        tokens.Token = null;

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.AreEqual(DiscordFailure.TokenMissing, result.Failure);
        Assert.IsEmpty(discord.Requests);
    }

    [TestMethod]
    public async Task A429_IsRetriedOnce_AfterTheRetryAfterSecondsInTheBody()
    {
        discord.Answer("users/@me", HttpStatusCode.TooManyRequests, "{\"message\":\"You are being rate limited.\",\"retry_after\":2.5,\"global\":false}",
                r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)))
            .Json("users/@me", new { id = Bot, username = "EventBot" });

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.IsTrue(result.Ok, result.Message);
        Assert.AreEqual(2, discord.Count("users/@me"));
        // The body's retry_after (2.5 s) wins over the header's whole seconds.
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(2.5) }, delays);
    }

    [TestMethod]
    public async Task A429WithoutABodyField_WaitsForTheRetryAfterHeader()
    {
        discord.Answer("users/@me", HttpStatusCode.TooManyRequests, "", r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3)))
            .Json("users/@me", new { id = Bot, username = "EventBot" });

        Assert.IsTrue((await Client().GetCurrentUserAsync(Ct)).Ok);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(3) }, delays);
    }

    [TestMethod]
    public async Task ASecond429_IsNotRetriedAgain_AndIsRateLimited()
    {
        discord.Answer("users/@me", HttpStatusCode.TooManyRequests, "{\"retry_after\":0.25}");

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.AreEqual(DiscordFailure.RateLimited, result.Failure);
        Assert.AreEqual(2, discord.Count("users/@me"), "one try and exactly one retry");
        Assert.HasCount(1, delays);
    }

    [TestMethod]
    public async Task A429AskingForMoreThanTenSeconds_IsNotWaitedFor_AndIsRateLimited()
    {
        discord.Answer("users/@me", HttpStatusCode.TooManyRequests, "{\"retry_after\":10.5}")
            .Json("users/@me", new { id = Bot, username = "EventBot" });

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.AreEqual(DiscordFailure.RateLimited, result.Failure);
        Assert.AreEqual(1, discord.Count("users/@me"));
        Assert.IsEmpty(delays);
    }

    [TestMethod]
    public async Task A429AskingForExactlyTenSeconds_IsWaitedForAndRetried()
    {
        discord.Answer("users/@me", HttpStatusCode.TooManyRequests, "{\"retry_after\":10}")
            .Json("users/@me", new { id = Bot, username = "EventBot" });

        Assert.IsTrue((await Client().GetCurrentUserAsync(Ct)).Ok);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(10) }, delays);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, "TokenRejected", "Discord rejected the bot token (401). Paste the current token from the Developer Portal.")]
    [DataRow(HttpStatusCode.Forbidden, "MissingAccess", "The bot has no access to the server (403). Invite it to the server and give it access.")]
    [DataRow(HttpStatusCode.NotFound, "NotFound", "Discord found no server with that id (404). Check the id.")]
    [DataRow(HttpStatusCode.InternalServerError, "Transient", "Discord had a problem (HTTP 500). Try again shortly.")]
    [DataRow(HttpStatusCode.BadGateway, "Transient", "Discord had a problem (HTTP 502). Try again shortly.")]
    [DataRow(HttpStatusCode.BadRequest, "Unexpected", "Discord refused the request for the server (HTTP 400).")]
    public async Task AFailureStatus_MapsToItsFailure_WithAPlainMessage(HttpStatusCode status, string failure, string message)
    {
        discord.Answer($"guilds/{Guild}", status, "{\"message\":\"x\",\"code\":0}");

        var result = await Client().GetGuildAsync(Guild, Ct);

        Assert.AreEqual((failure, message), (result.Failure.ToString(), result.Message));
        Assert.DoesNotContain(Token, result.Message);
        Assert.IsEmpty(delays, "only a 429 is retried");
        Assert.AreEqual(1, discord.Count($"guilds/{Guild}"));
    }

    [TestMethod]
    public async Task NoConnection_IsTransient()
    {
        discord.Throws("users/@me");

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.AreEqual((DiscordFailure.Transient, "Could not reach Discord. Try again shortly."), (result.Failure, result.Message));
    }

    [TestMethod]
    public async Task AFailingTokenStore_IsTokenUnavailable_WithAMessageThatNeverCarriesTheStoresText()
    {
        tokens.Failure = new InvalidOperationException($"vault said: secret value {Token}");

        var result = await Client().GetCurrentUserAsync(Ct);

        Assert.AreEqual(DiscordFailure.TokenUnavailable, result.Failure);
        Assert.DoesNotContain(Token, result.Message);
        Assert.IsEmpty(discord.Requests);
    }
}
