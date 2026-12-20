using System.Net;
using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// Closing votes automatically (#306): every 15 minutes, never on start, only while its own setting is on. It closes
/// every vote that is due (posted with a poll, not closed, the Event not past), soonest Event first, at most 5 a run,
/// through the button's own service, and never ends a poll early.
/// </summary>
[TestClass]
public sealed class DiscordVoteTimerTests
{
    private readonly VoteHarness h = new();

    public DiscordVoteTimerTests() => h.Post.Settings(closeVote: true);

    private static TimerTriggerAttribute Trigger() =>
        typeof(DiscordVoteTimerFunctions).GetMethod(nameof(DiscordVoteTimerFunctions.Run))!
            .GetParameters().Select(p => p.GetCustomAttribute<TimerTriggerAttribute>()).Single(a => a is not null)!;

    // An Event with its own poll message id, so each has its own Discord answers.
    private async Task<(Shared.Entities.EventEntity Event, string Message)> SeedAsync(double hoursAhead, int index, bool ended = true)
    {
        var message = (900000000000000200L + index).ToString();
        var e = await h.SeedPolledAsync(hoursAhead, message);
        h.PollShows([(7, 2)], endedMinutesAgo: ended ? 30 : -30, id: message);
        return (e, message);
    }

    [TestMethod]
    public void ItRunsEvery15MinutesInUtc_AndNeverWhenTheHostStarts_WithNoHttpTrigger()
    {
        Assert.AreEqual("0 */15 * * * *", Trigger().Schedule);
        Assert.IsFalse(Trigger().RunOnStartup);
        var function = Assert.ContainsSingle(typeof(DiscordVoteTimerFunctions).GetMethods().Where(m => m.GetCustomAttribute<FunctionAttribute>() is not null));
        Assert.AreEqual("CloseDueDiscordVotes", function.GetCustomAttribute<FunctionAttribute>()!.Name);
        Assert.IsFalse(function.GetParameters().Any(p => p.GetCustomAttribute<HttpTriggerAttribute>() is not null));
    }

    [TestMethod]
    public async Task OffByDefault_ItClosesNothing_AndCallsNothing()
    {
        h.Post.Settings(automation: true);
        await SeedAsync(10, 1);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
        StringAssert.Contains(h.Logged(), "Closing votes automatically did nothing: it is off.");
        Assert.IsFalse(new DiscordSettings().CloseVoteAutomation);
        Assert.IsFalse(new DiscordSettingsEntity().CloseVoteAutomation);
    }

    [TestMethod]
    public async Task WithNoToken_OrNoSettingsRow_ItClosesNothing()
    {
        await SeedAsync(10, 1);
        h.Post.Tokens.Token = null;
        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        h.Post.Tokens.Token = Token;
        h.Post.SettingsRows.Clear();
        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task OnlyDueVotesAreClosed_PastEvents_ClosedRows_NoPoll_AndRunningPollsAreLeft()
    {
        var due = await SeedAsync(10, 1);
        var past = await SeedAsync(-2, 2);
        var running = await SeedAsync(30, 3, ended: false);
        var closed = await SeedAsync(12, 4);
        var closedRow = h.Row(closed.Event.Id);
        closedRow.ClosedAt = PostHarness.Now.AddHours(-1);
        h.Post.SeedPost(closedRow);
        var announcementOnly = await h.Post.SeedEventAsync(20);
        h.Post.SeedPost(new DiscordPostEntity { Id = announcementOnly.Id, AnnouncementChannelId = Announcement, AnnouncementMessageId = "900000000000000301", PostedAt = PostHarness.Now });
        var notPosted = await h.Post.SeedEventAsync(20);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.IsNotNull(h.Row(due.Event.Id).ClosedAt);
        Assert.AreEqual(0, h.Discord.Count(VoteHarness.MessagePath(past.Message)), "a past Event is not read");
        Assert.AreEqual(0, h.Discord.Count(VoteHarness.MessagePath(closed.Message)), "a closed row is not read");
        Assert.AreEqual(1, h.Discord.Count(VoteHarness.MessagePath(running.Message)), "a running poll is read");
        Assert.AreEqual(0, h.Discord.Count(VoteHarness.ExpirePath(running.Message)), "and never ended early");
        Assert.IsNull(h.Row(running.Event.Id).ClosedAt);
        Assert.IsNull(h.Post.Stored(notPosted.Id));
        Assert.IsNull(h.Row(announcementOnly.Id).ClosedAt);
        Assert.AreEqual(1, h.ResultPosts());
        Assert.IsFalse(h.TimerLog.Entries.Any(l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Warning), "a running poll is skipped silently");
    }

    [TestMethod]
    public async Task AtMostFivePerRun_SoonestFirst_AndTheRestNextRun()
    {
        var seeded = new List<Guid>();
        foreach (var (hours, i) in new[] { 40.0, 5, 30, 10, 25, 15, 20 }.Select((x, i) => (x, i)))
            seeded.Add((await SeedAsync(hours, i)).Event.Id);

        Assert.AreEqual(5, await h.Timer.RunOnceAsync(CancellationToken.None));

        var reads = h.Discord.Requests.Where(r => r.Method == HttpMethod.Get).Select(r => r.Uri.AbsolutePath).ToList();
        var order = new[] { 1, 3, 5, 6, 4 }.Select(i => "/api/v10/" + VoteHarness.MessagePath((900000000000000200L + i).ToString())).ToList();
        CollectionAssert.AreEqual(order, reads, "soonest first");
        StringAssert.Contains(h.Logged(), "closed 5 votes this run; 2 more wait for the next runs.");

        Assert.AreEqual(2, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.AreEqual(7, seeded.Count(id => h.Row(id).ClosedAt is not null));
        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task AFailingEvent_IsLoggedWithItsIdResultAndKind_WithoutTheToken_AndTheOthersAreClosed()
    {
        var failing = await SeedAsync(5, 1);
        var other = await SeedAsync(8, 2);
        h.Discord.Reset(VoteHarness.MessagePath(failing.Message)).Answer(VoteHarness.MessagePath(failing.Message), HttpStatusCode.Forbidden);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.IsNotNull(h.Row(other.Event.Id).ClosedAt);
        var warning = h.TimerLog.Entries.Single(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.AreEqual($"Closing votes automatically did not close the vote of Event {failing.Event.Id} (Failed, MissingAccess).", warning.Message);
        Assert.IsNull(warning.Exception);
        Assert.DoesNotContain(Token, h.Logged());
    }

    [TestMethod]
    public async Task AVoteDiscordIsStillCounting_IsTriedAgainNextRun_ANoVotesClose_IsNot()
    {
        var counting = await SeedAsync(5, 1);
        h.PollShows([(7, 2)], finalized: false, id: counting.Message);
        var nobody = await SeedAsync(6, 2);
        h.PollShows([], id: nobody.Message);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.AreEqual(DiscordVoteText.NobodyVoted, h.Row(nobody.Event.Id).ResultNote);
        Assert.IsFalse(h.TimerLog.Entries.Any(l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Warning), "still counting is no failure");
        StringAssert.Contains(h.Logged(), $"will try the vote of Event {counting.Event.Id} again next run: {DiscordVoteText.StillCounting}");

        h.PollShows([(7, 2)], finalized: true, id: counting.Message);
        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.AreEqual(1, h.Discord.Count(VoteHarness.MessagePath(nobody.Message)), "the no-votes row is not read again");
        Assert.AreEqual(2, h.Discord.Count(VoteHarness.MessagePath(counting.Message)));
        Assert.AreEqual(counting.Event.Selections[0].Activity.Id, h.Event(counting.Event.Id).WinnerActivityId);
    }

    [TestMethod]
    public async Task AStorageFailureForOneEvent_IsLoggedWithItsIdAndKind_AndTheOthersAreClosed()
    {
        var failing = await SeedAsync(5, 1);
        var other = await SeedAsync(8, 2);
        var thrown = false;
        h.Post.BeforeEventUpdate = () =>
        {
            if (thrown) return;
            thrown = true;
            throw new Azure.RequestFailedException(503, $"busy, token {Token}", "ServerBusy", null);
        };

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.IsNotNull(h.Row(other.Event.Id).ClosedAt);
        var warning = h.TimerLog.Entries.Single(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.AreEqual($"Closing votes automatically did not close the vote of Event {failing.Event.Id} (Exception, RequestFailedException).", warning.Message);
        Assert.IsNull(warning.Exception);
        Assert.DoesNotContain(Token, h.Logged());
        Assert.DoesNotContain("busy", h.Logged());
    }

    [TestMethod]
    public async Task AnEventWithAWinnerChosenByHand_IsLeftAlone_WithNoCallAndNoWarning()
    {
        var byHand = await SeedAsync(5, 1);
        var stored = h.Event(byHand.Event.Id);
        stored.WinnerActivityId = stored.Selections[2].Activity.Id;
        await h.Post.Events.UpsertAsync(stored);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.IsEmpty(h.Discord.Requests);
        Assert.IsFalse(h.TimerLog.Entries.Any(l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Warning), h.Logged());
        Assert.AreEqual(stored.Selections[2].Activity.Id, h.Event(byHand.Event.Id).WinnerActivityId);
    }

    [TestMethod]
    public async Task ATokenStoreThatThrows_EndsTheRun_LoggingOnlyTheExceptionType()
    {
        await SeedAsync(5, 1);
        h.Post.Tokens.Failure = new InvalidOperationException($"vault said {Token}");

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));

        StringAssert.Contains(h.Logged(), "Closing votes automatically failed (InvalidOperationException).");
        Assert.DoesNotContain(Token, h.Logged());
    }
}
