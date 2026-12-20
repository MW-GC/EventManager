using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// <c>GET</c> and <c>PUT api/discord/settings</c> (#304): the defaults before the first save, the conditional-write rule
/// Event metrics follow (no If-Match only creates, an If-Match replaces while it matches, anything else is 409), the
/// id rule, and the token's status in place of the token.
/// </summary>
[TestClass]
public sealed class DiscordSettingsRouteTests
{
    private readonly DiscordHarness h = new();

    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    private static HttpRequest Put(object body, string? ifMatch = null)
    {
        var req = TestRequests.Json(body);
        if (ifMatch is not null) req.Headers.IfMatch = ifMatch;
        return req;
    }

    private static string? ETagHeader(HttpRequest req) =>
        req.HttpContext.Response.Headers.ETag.ToString() is { Length: > 0 } tag ? tag : null;

    private int Writes() => h.Table.Invocations.Count(i => i.Method.Name is nameof(TableClient.AddEntityAsync)
        or nameof(TableClient.UpdateEntityAsync) or nameof(TableClient.UpsertEntityAsync));

    [TestMethod]
    public async Task BeforeTheFirstSave_TheSettingsAreEmpty_AutomationIsOff_NoTokenIsSet_AndThereIsNoETag()
    {
        var req = TestRequests.Empty();

        var settings = ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(req, Ct));

        Assert.AreEqual(("", "", "", false, DiscordTokenStatus.NotSet),
            (settings.GuildId, settings.AnnouncementChannelId, settings.PollChannelId, settings.AutomationEnabled, settings.TokenStatus));
        Assert.IsNull(ETagHeader(req));
    }

    [TestMethod]
    public void ANewSettingsObject_HasAutomationOff()
    {
        Assert.IsFalse(new DiscordSettings().AutomationEnabled);
        Assert.IsFalse(new DiscordSettingsEntity().AutomationEnabled);
    }

    [TestMethod]
    public async Task AFirstSaveWithoutIfMatch_StoresTheRow_TrimmedAndWithEachIdInItsOwnField_AndAnswersItsETag()
    {
        var req = Put(new { guildId = $" {Guild} ", announcementChannelId = Announcement, pollChannelId = Poll, automationEnabled = true });

        var saved = ApiResults.Value<DiscordSettings>(await h.Api.PutSettings(req, Ct));

        var row = Assert.ContainsSingle(h.Rows.Values);
        Assert.AreEqual((Guild, Announcement, Poll, true), (row.GuildId, row.AnnouncementChannelId, row.PollChannelId, row.AutomationEnabled));
        Assert.AreEqual(DiscordSettingsStore.Partition, row.PartitionKey);
        Assert.AreEqual(DiscordSettingsStore.RowId, row.Id);
        Assert.AreEqual((Guild, Announcement, Poll, true), (saved.GuildId, saved.AnnouncementChannelId, saved.PollChannelId, saved.AutomationEnabled));
        Assert.AreEqual(row.ETag.ToString(), ETagHeader(req));
    }

    [TestMethod]
    public async Task ASaveThatLeavesAutomationOut_StoresItOff()
    {
        await h.Api.PutSettings(Put(new { guildId = Guild }), Ct);

        Assert.IsFalse(Assert.ContainsSingle(h.Rows.Values).AutomationEnabled);
    }

    [TestMethod]
    public async Task AReadAfterASave_ReturnsTheStoredValuesAndTheSameETag()
    {
        var stored = h.Seed(automation: true);
        var req = TestRequests.Empty();

        var settings = ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(req, Ct));

        Assert.AreEqual((Guild, Announcement, Poll, true), (settings.GuildId, settings.AnnouncementChannelId, settings.PollChannelId, settings.AutomationEnabled));
        Assert.AreEqual(stored.ETag.ToString(), ETagHeader(req));
    }

    [TestMethod]
    public async Task ASaveWithoutIfMatch_WhenARowIsStored_Is409_AndChangesNothing()
    {
        h.Seed(guild: Guild);

        var result = await h.Api.PutSettings(Put(new { guildId = OtherGuild }), Ct);

        Assert.AreEqual(StatusCodes.Status409Conflict, ApiResults.Status(result));
        Assert.AreEqual(Guild, Assert.ContainsSingle(h.Rows.Values).GuildId);
    }

    [TestMethod]
    public async Task ASaveWithTheCurrentETag_ReplacesTheRow_AndAnswersTheNewETag()
    {
        var stored = h.Seed(guild: Guild, automation: false);
        var req = Put(new { guildId = OtherGuild, automationEnabled = true }, stored.ETag.ToString());

        Assert.AreEqual(StatusCodes.Status200OK, ApiResults.Status(await h.Api.PutSettings(req, Ct)));

        var row = Assert.ContainsSingle(h.Rows.Values);
        Assert.AreEqual((OtherGuild, "", true), (row.GuildId, row.PollChannelId, row.AutomationEnabled));
        Assert.AreNotEqual(stored.ETag, row.ETag);
        Assert.AreEqual(row.ETag.ToString(), ETagHeader(req));
    }

    [TestMethod]
    public async Task ASaveWithAStaleETag_Is409_AndChangesNothing()
    {
        h.Seed(guild: Guild);

        var result = await h.Api.PutSettings(Put(new { guildId = OtherGuild }, TableMocks.NextETag().ToString()), Ct);

        Assert.AreEqual(StatusCodes.Status409Conflict, ApiResults.Status(result));
        Assert.AreEqual(Guild, Assert.ContainsSingle(h.Rows.Values).GuildId);
    }

    [TestMethod]
    public async Task ASaveWithAnIfMatch_WhenNoRowIsStored_Is409_AndCreatesNothing()
    {
        var result = await h.Api.PutSettings(Put(new { guildId = Guild }, "*"), Ct);

        Assert.AreEqual(StatusCodes.Status409Conflict, ApiResults.Status(result));
        Assert.IsEmpty(h.Rows);
    }

    [TestMethod]
    public async Task ATokenStatusInTheBody_IsIgnored()
    {
        await h.Api.PutSettings(Put(new { guildId = Guild, tokenStatus = "Set" }), Ct);
        var settings = ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(TestRequests.Empty(), Ct));

        Assert.AreEqual(DiscordTokenStatus.NotSet, settings.TokenStatus);
    }

    [TestMethod]
    [DataRow("guildId", "Server id")]
    [DataRow("announcementChannelId", "Announcement channel id")]
    [DataRow("pollChannelId", "Poll channel id")]
    public async Task AnIdThatIsNotASnowflake_Is400_NamingTheField_AndNothingIsWritten(string field, string label)
    {
        var body = new Dictionary<string, object> { [field] = "1234567890123456" };

        var result = await h.Api.PutSettings(Put(body), Ct);

        Assert.AreEqual(StatusCodes.Status400BadRequest, ApiResults.Status(result));
        Assert.AreEqual($"{label} must be empty or a Discord id (17 to 20 digits).", ApiResults.Message(result));
        Assert.AreEqual(0, Writes());
    }

    [TestMethod]
    [DataRow("12345678901234567", true, DisplayName = "17 digits")]
    [DataRow("12345678901234567890", true, DisplayName = "20 digits")]
    [DataRow("", true, DisplayName = "empty")]
    [DataRow("1234567890123456", false, DisplayName = "16 digits")]
    [DataRow("123456789012345678901", false, DisplayName = "21 digits")]
    [DataRow("12345678901234567a", false, DisplayName = "a letter")]
    [DataRow("-12345678901234567", false, DisplayName = "a sign")]
    [DataRow("１２３４５６７８９０１２３４５６７", false, DisplayName = "full-width digits")]
    public void TheIdRule_AcceptsEmptyOr17To20AsciiDigits(string value, bool accepted)
    {
        Assert.AreEqual(accepted, DiscordIds.Message(DiscordIds.GuildLabel, value) is null);
    }

    [TestMethod]
    public async Task AStorageOutageOnSave_Is503()
    {
        h.Table.Setup(t => t.AddEntityAsync(It.IsAny<DiscordSettingsEntity>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Azure.RequestFailedException(503, "Server busy"));

        var result = await h.Api.PutSettings(Put(new { guildId = Guild }), Ct);

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, ApiResults.Status(result));
    }

    [TestMethod]
    public async Task TheGet_ReportsTheTokenStatus()
    {
        Assert.AreEqual(DiscordTokenStatus.NotSet, ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(TestRequests.Empty(), Ct)).TokenStatus);
        h.Tokens.Token = Token;
        Assert.AreEqual(DiscordTokenStatus.Set, ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(TestRequests.Empty(), Ct)).TokenStatus);
    }

    [TestMethod]
    public async Task AMalformedBody_Is400()
    {
        var result = await h.Api.PutSettings(TestRequests.Raw("{not json"), Ct);

        Assert.IsInstanceOfType<BadRequestObjectResult>(result);
    }
}
