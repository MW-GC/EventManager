using Azure;
using MW_GC.EventManager.API.Discord;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// A created message's id is kept (#305): once Discord has created the announcement, its id is saved whatever the
/// caller's token says, and a save that throws gives up the claim, logs the ids Discord gave (never the token or the
/// exception's text) and answers Failed. A second post then adds only the poll: no second announcement.
/// </summary>
[TestClass]
public sealed class DiscordPostInterruptedTests
{
    private const string FirstMessage = "900000000000000001";
    private readonly PostHarness h = new();

    [TestMethod]
    public async Task TheSaveAfterTheAnnouncementThrows_IsA502_LogsTheMessageId_AndGivesUpTheClaim()
    {
        var e = await h.SeedEventAsync(72);
        var thrown = false;
        h.BeforePostWrite = kind =>
        {
            // The first update is the save of the announcement's id, right after Discord created it.
            if (kind != "update" || thrown) return;
            thrown = true;
            throw new RequestFailedException(503, "The server is busy.", "ServerBusy", null);
        };

        var failed = await h.PostAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(failed));
        Assert.AreEqual(DiscordPostService.InterruptedMessage, PostResults.Body(failed).Message);
        Assert.AreEqual(0, h.Discord.Count(PostHarness.PollMessages), "nothing more is sent once a save failed");
        AssertLoggedAndReleased(e.Id);
        Assert.DoesNotContain("The server is busy", h.Logged(), "no exception text is logged");

        await AssertTheNextPostAddsOnlyThePollAsync(e.Id);
    }

    [TestMethod]
    public async Task ACallerCancelledRightAfterTheAnnouncement_StillSavesItsId_AnswersFailed_AndGivesUpTheClaim()
    {
        var e = await h.SeedEventAsync(72);
        using var cancel = new CancellationTokenSource();
        h.BeforePostWrite = kind =>
        {
            // The caller goes away between Discord's answer and the save of the announcement's id.
            if (kind == "update" && !cancel.IsCancellationRequested) cancel.Cancel();
        };

        var outcome = await h.Service.PostAsync(e.Id, replace: false, cancel.Token);

        Assert.AreEqual(DiscordPostResult.Failed, outcome.Result);
        Assert.AreEqual(DiscordPostService.InterruptedMessage, outcome.Message);
        Assert.AreEqual(0, h.CancelledWrites, "no save after a create is sent with the caller's cancelled token");
        AssertLoggedAndReleased(e.Id);

        h.BeforePostWrite = null;
        await AssertTheNextPostAddsOnlyThePollAsync(e.Id);
    }

    [TestMethod]
    public async Task ACallerCancelledRightAfterThePoll_StillSavesThePollIdAndItsAnswerMap_AndThePostIsComplete()
    {
        var e = await h.SeedEventAsync(72);
        using var cancel = new CancellationTokenSource();
        var updates = 0;
        h.BeforePostWrite = kind =>
        {
            // The second update is the save that follows the poll's create (its id, the answer map and PostedAt).
            if (kind == "update" && ++updates == 2) cancel.Cancel();
        };

        var outcome = await h.Service.PostAsync(e.Id, replace: false, cancel.Token);

        Assert.AreEqual(DiscordPostResult.Posted, outcome.Result, outcome.Message);
        Assert.AreEqual(0, h.CancelledWrites, "no save after a create is sent with the caller's cancelled token");
        var row = h.Stored(e.Id)!;
        Assert.AreEqual((Poll, "900000000000000002"), (row.PollChannelId, row.PollMessageId));
        Assert.HasCount(3, row.Answers());
        Assert.AreEqual(PostHarness.Now, row.PostedAt);
        Assert.IsNull(row.ClaimedAt);
    }

    // The announcement's id is stored, the claim is given up, and the Warning names the message and its channel.
    private void AssertLoggedAndReleased(Guid eventId)
    {
        var row = h.Stored(eventId)!;
        Assert.AreEqual((Announcement, FirstMessage), (row.AnnouncementChannelId, row.AnnouncementMessageId));
        Assert.IsNull(row.ClaimedAt, "the claim is given up, so the next post need not wait");
        Assert.IsNull(row.PostedAt);
        var warning = h.ServiceLog.Entries.Single(l => l.Message.Contains(FirstMessage));
        Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, warning.Level);
        Assert.Contains(Announcement, warning.Message);
        Assert.IsNull(warning.Exception);
        Assert.DoesNotContain(Token, h.Logged());
    }

    private async Task AssertTheNextPostAddsOnlyThePollAsync(Guid eventId)
    {
        var again = await h.PostAsync(eventId);

        Assert.AreEqual(200, PostResults.Status(again), PostResults.Body(again).Message);
        Assert.AreEqual(1, h.Discord.Count(PostHarness.AnnouncementMessages), "no second announcement");
        Assert.AreEqual(1, h.Discord.Count(PostHarness.PollMessages));
        Assert.AreEqual(FirstMessage, h.Stored(eventId)!.AnnouncementMessageId);
    }
}
