using System.Net;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// The settings side of closing the vote (#306): the switch is stored on the settings row beside Automation (off by
/// default, saved, read back), and the connection check names Read Message History in the poll channel, which reading
/// the vote's results needs. Also: a replace forgets the closed vote of the poll it deleted.
/// </summary>
[TestClass]
public sealed class DiscordVoteSettingsTests
{
    private readonly DiscordHarness h = new();

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CloseVoteAutomation_IsOffBeforeTheFirstSave_SavedAndReadBack_AndApartFromAutomation()
    {
        var before = ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(TestRequests.Empty(), TestContext.CancellationToken));
        Assert.IsFalse(before.CloseVoteAutomation);

        await h.Api.PutSettings(TestRequests.Json(new { guildId = Guild, automationEnabled = false, closeVoteAutomation = true }), TestContext.CancellationToken);

        var row = Assert.ContainsSingle(h.Rows.Values);
        Assert.AreEqual((true, false), (row.CloseVoteAutomation, row.AutomationEnabled));
        var read = ApiResults.Value<DiscordSettings>(await h.Api.GetSettings(TestRequests.Empty(), TestContext.CancellationToken));
        Assert.AreEqual((true, false), (read.CloseVoteAutomation, read.AutomationEnabled));
    }

    [TestMethod]
    public async Task ASaveThatLeavesItOut_StoresItOff()
    {
        var stored = h.Seed();
        stored.CloseVoteAutomation = true;
        var req = TestRequests.Json(new { guildId = Guild });
        req.Headers.IfMatch = stored.ETag.ToString();

        await h.Api.PutSettings(req, TestContext.CancellationToken);

        Assert.IsFalse(Assert.ContainsSingle(h.Rows.Values).CloseVoteAutomation);
    }

    [TestMethod]
    public void ReadMessageHistory_IsBit16_AndNeededInThePollChannelOnly()
    {
        CollectionAssert.AreEqual(new[] { "Read Message History" }, DiscordPermissionBits.Missing(Bits.AllChannel, DiscordPermissionBits.PollChannel));
        // Bits.ReadMessageHistory is the literal 0x10000 (READ_MESSAGE_HISTORY, 1 << 16, Discord's permissions topic).
        Assert.IsEmpty(DiscordPermissionBits.Missing(Bits.AllChannel | Bits.ReadMessageHistory, DiscordPermissionBits.PollChannel));
        Assert.IsEmpty(DiscordPermissionBits.Missing(Bits.AllChannel, DiscordPermissionBits.Channel), "the announcement channel does not need it");
    }

    [TestMethod]
    public async Task TheCheck_NamesReadMessageHistory_WhenThePollChannelLacksIt()
    {
        h.Seed();
        h.Tokens.Token = Token;
        h.Discord.AllGood(pollBits: Bits.AllChannel);

        var steps = ApiResults.Value<List<DiscordCheckStep>>(await h.Api.Check(TestRequests.Empty(), TestContext.CancellationToken));

        var poll = steps.Single(s => s.Name == "Poll channel permissions");
        Assert.AreEqual((DiscordCheckOutcome.Failed, "The bot is missing: Read Message History."), (poll.Outcome, poll.Message));
        Assert.AreEqual(DiscordCheckOutcome.Ok, steps.Single(s => s.Name == "Announcement channel permissions").Outcome);
    }
}

/// <summary>A replace (#305) deletes the poll, so the vote it closed (#306) is forgotten with it.</summary>
[TestClass]
public sealed class DiscordVoteReplaceTests
{
    [TestMethod]
    public async Task AReplace_ClearsTheClosedVoteOfThePollItDeleted()
    {
        var h = new VoteHarness();
        var e = await h.SeedPolledAsync(hoursAhead: 72);
        h.PollShows([]);
        await h.CloseAsync(e.Id);
        Assert.IsNotNull(h.Row(e.Id).ClosedAt);
        h.Discord.Answer(PostHarness.Message(Announcement, VoteHarness.AnnouncementMessage), HttpStatusCode.NoContent)
            .Reset(VoteHarness.MessagePath()).Answer(VoteHarness.MessagePath(), HttpStatusCode.NoContent);
        h.Discord.Reset(PostHarness.PollMessages).Generate(PostHarness.PollMessages, _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"id\":\"900000000000000999\",\"poll\":{\"answers\":[{\"answer_id\":1},{\"answer_id\":2},{\"answer_id\":3}]}}"),
        });

        Assert.AreEqual(200, PostResults.Status(await h.Post.PostAsync(e.Id, replace: true)));

        var row = h.Row(e.Id);
        Assert.AreEqual("900000000000000999", row.PollMessageId);
        Assert.AreEqual(((DateTimeOffset?)null, "", "", (Guid?)null, 0, ""),
            (row.ClosedAt, row.ResultNote, row.ResultMessageId, row.PickedActivityId, row.PickedVotes, row.PickedName));
    }
}
