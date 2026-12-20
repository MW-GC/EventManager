using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Azure.Data.Tables;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// The message calls of <see cref="DiscordClient"/> (#305) against the fake Discord: Create Message's path, headers
/// and failure mapping (400 and 429-after-retry added to #304's), Delete Message, and the development-only
/// <c>EM_DISCORD_API_BASE</c>.
/// </summary>
[TestClass]
public sealed class DiscordMessageClientTests
{
    private readonly FakeDiscord discord = new();
    private readonly MemoryTokenStore tokens = new() { Token = Token };
    private readonly List<TimeSpan> delays = [];

    private DiscordClient Client() => DiscordHarness.NewClient(discord, tokens, delays);

    private static DiscordMessageCreate Message() => new("hello", "a0nonce", true, DiscordAllowedMentions.None, null);

    private static string Messages => $"channels/{Announcement}/messages";

    [TestMethod]
    public async Task CreateMessage_PostsTheJsonBody_WithTheBotHeaders_AndReadsTheMessage()
    {
        discord.Json(Messages, new { id = "900000000000000001", channel_id = Announcement });

        var result = await Client().CreateMessageAsync(Announcement, Message(), "announcement", CancellationToken.None);

        Assert.IsTrue(result.Ok, result.Message);
        Assert.AreEqual("900000000000000001", result.Value!.Id);
        var request = Assert.ContainsSingle(discord.Requests);
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.AreEqual($"https://discord.com/api/v10/{Messages}", request.Uri.ToString());
        Assert.AreEqual($"Bot {Token}", request.Authorization);
        Assert.AreEqual("{\"content\":\"hello\",\"nonce\":\"a0nonce\",\"enforce_nonce\":true,\"allowed_mentions\":{\"parse\":[]}}", request.Body);
    }

    [TestMethod]
    public async Task CreateMessage_A400_IsBadPayload_WithAPlainMessage()
    {
        discord.Answer(Messages, HttpStatusCode.BadRequest, "{\"message\":\"Invalid Form Body\",\"code\":50035}");

        var result = await Client().CreateMessageAsync(Announcement, Message(), "poll", CancellationToken.None);

        Assert.AreEqual((DiscordFailure.BadPayload, "Discord refused the poll as invalid (HTTP 400). Nothing was posted for it."), (result.Failure, result.Message));
    }

    [TestMethod]
    public async Task CreateMessage_A429AfterTheOneRetry_IsRateLimited_AndSaysTheRetryDidNotHelp()
    {
        discord.Answer(Messages, HttpStatusCode.TooManyRequests, "{\"retry_after\":0.5}");

        var result = await Client().CreateMessageAsync(Announcement, Message(), "announcement", CancellationToken.None);

        Assert.AreEqual(DiscordFailure.RateLimited, result.Failure);
        Assert.AreEqual("Discord is rate limiting the bot (429) even after one retry. Try again later.", result.Message);
        Assert.AreEqual(2, discord.Count(Messages));
        // The retry sent the same body again.
        Assert.AreEqual(discord.Requests[0].Body, discord.Requests[1].Body);
    }

    [TestMethod]
    public async Task CreateMessage_ToAChannelThatIsNotASnowflake_SendsNothing()
    {
        var result = await Client().CreateMessageAsync("../users/@me", Message(), "announcement", CancellationToken.None);

        Assert.AreEqual(DiscordFailure.NotFound, result.Failure);
        Assert.IsEmpty(discord.Requests);
    }

    [TestMethod]
    public async Task DeleteMessage_SendsADelete_AndA204IsOk_A404IsNotFound()
    {
        discord.Answer($"{Messages}/900000000000000001", HttpStatusCode.NoContent, "");

        var deleted = await Client().DeleteMessageAsync(Announcement, "900000000000000001", "old announcement", CancellationToken.None);
        var gone = await Client().DeleteMessageAsync(Announcement, "900000000000000002", "old announcement", CancellationToken.None);

        Assert.IsTrue(deleted.Ok, deleted.Message);
        Assert.AreEqual(DiscordFailure.NotFound, gone.Failure);
        Assert.IsTrue(discord.Requests.All(r => r.Method == HttpMethod.Delete && r.Body is null));
    }

    [TestMethod]
    public async Task AReadKeepsItsOwnWording_ForA400()
    {
        discord.Answer($"guilds/{Guild}", HttpStatusCode.BadRequest);

        var result = await Client().GetGuildAsync(Guild, CancellationToken.None);

        Assert.AreEqual((DiscordFailure.Unexpected, "Discord refused the request for the server (HTTP 400)."), (result.Failure, result.Message));
    }

    [TestMethod]
    [DataRow("http://127.0.0.1:5999/api/v10", "Development", "http://127.0.0.1:5999/api/v10/", DisplayName = "Development: the setting, with its slash")]
    [DataRow("http://127.0.0.1:5999/api/v10/", "development", "http://127.0.0.1:5999/api/v10/", DisplayName = "development, any case")]
    [DataRow("http://127.0.0.1:5999/api/v10", "Production", "https://discord.com/api/v10/", DisplayName = "Production: ignored")]
    [DataRow("http://127.0.0.1:5999/api/v10", null, "https://discord.com/api/v10/", DisplayName = "no environment: ignored")]
    [DataRow("http://127.0.0.1:5999/api/v10", "Staging", "https://discord.com/api/v10/", DisplayName = "Staging: ignored")]
    [DataRow("ftp://127.0.0.1/api", "Development", "https://discord.com/api/v10/", DisplayName = "Development, not http: ignored")]
    [DataRow("not a uri", "Development", "https://discord.com/api/v10/", DisplayName = "Development, not an address: ignored")]
    [DataRow(null, "Development", "https://discord.com/api/v10/", DisplayName = "Development, no setting")]
    public void TheApiBaseSetting_IsHonouredOnlyInDevelopment(string? setting, string? environment, string expected)
    {
        Assert.AreEqual(new Uri(expected), DiscordRegistration.ApiBase(setting, environment));
    }

    // The setting's name, written out once (Program.cs reads it by this constant): a rename would silently drop it.
    [TestMethod]
    public void TheApiBaseSettingsName_IsUnchanged() =>
        CollectionAssert.AreEqual(new[] { "EM_DISCORD_API_BASE" }, new[] { DiscordRegistration.ApiBaseVariable });

    [TestMethod]
    [DataRow("Development", "http://127.0.0.1:5999/api/v10/")]
    [DataRow("Production", "https://discord.com/api/v10/")]
    public void TheRegisteredClient_UsesTheApiBaseTheEnvironmentAllows(string environment, string expected)
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(It.IsAny<string>())).Returns(new Mock<TableClient>().Object);
        var services = new ServiceCollection().AddSingleton(service.Object).AddLogging();
        services.AddTableStores();
        using var provider = services.AddDiscord("https://em-vault.vault.azure.net/", environment, "http://127.0.0.1:5999/api/v10").BuildServiceProvider();

        var client = provider.GetRequiredService<DiscordClient>();
        var http = (HttpClient)typeof(DiscordClient).GetField("_http", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(client)!;

        Assert.AreEqual(new Uri(expected), http.BaseAddress);
        Assert.IsNotNull(provider.GetRequiredService<DiscordPostService>());
    }
}
