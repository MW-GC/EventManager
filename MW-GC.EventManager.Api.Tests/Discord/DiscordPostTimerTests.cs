using System.Net;
using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// Automation (#305): every 15 minutes, never on start. It does nothing unless Automation is on and a token and both
/// channels are saved; it posts Events with no post that start between 25 hours and 7 days from now and have
/// Selections, at most 5 per run, soonest first, through the button's own service.
/// </summary>
[TestClass]
public sealed class DiscordPostTimerTests
{
    private readonly PostHarness h = new();

    public DiscordPostTimerTests() => h.Settings(automation: true);

    private static TimerTriggerAttribute Trigger() =>
        typeof(DiscordPostTimerFunctions).GetMethod(nameof(DiscordPostTimerFunctions.Run))!
            .GetParameters().Select(p => p.GetCustomAttribute<TimerTriggerAttribute>()).Single(a => a is not null)!;

    private int Announcements() => h.Discord.Count(PostHarness.AnnouncementMessages);

    [TestMethod]
    public void ItRunsEvery15MinutesInUtc_AndNeverWhenTheHostStarts_WithNoHttpTrigger()
    {
        Assert.AreEqual("0 */15 * * * *", Trigger().Schedule);
        Assert.IsFalse(Trigger().RunOnStartup);
        var function = Assert.ContainsSingle(typeof(DiscordPostTimerFunctions).GetMethods().Where(m => m.GetCustomAttribute<FunctionAttribute>() is not null));
        Assert.AreEqual("PostDueEventsToDiscord", function.GetCustomAttribute<FunctionAttribute>()!.Name);
        Assert.IsFalse(function.GetParameters().Any(p => p.GetCustomAttribute<HttpTriggerAttribute>() is not null));
        Assert.AreEqual(TimeSpan.FromDays(7), DiscordPostTimerFunctions.AutomationWindow);
    }

    [TestMethod]
    public async Task WithAutomationOff_ItPostsNothing_AndLogsWhy()
    {
        h.Settings(automation: false);
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
        StringAssert.Contains(h.Logged(), "Discord Automation did nothing: Automation is off.");
    }

    [TestMethod]
    public async Task WithNoSettingsRow_ItPostsNothing()
    {
        h.SettingsRows.Clear();
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task WithNoToken_ItPostsNothing()
    {
        h.Tokens.Token = null;
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
        StringAssert.Contains(h.Logged(), "no bot token is stored.");
    }

    [TestMethod]
    [DataRow("", Poll)]
    [DataRow(Announcement, "")]
    public async Task WithAChannelNotSaved_ItPostsNothing(string announcement, string poll)
    {
        h.Settings(announcement, poll, automation: true);
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task ItPostsADueEvent_ThroughTheButtonsService()
    {
        var e = await h.SeedEventAsync(72);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));
        var row = h.Stored(e.Id)!;
        Assert.AreNotEqual("", row.PollMessageId);
        Assert.AreEqual(DiscordPostPlan.Nonce(e.Id, 'a', 0), Assert.ContainsSingle(h.Sent(PostHarness.AnnouncementMessages)).GetProperty("nonce").GetString());
    }

    [TestMethod]
    public async Task ItSkipsEventsAlreadyPosted_TooClose_TooFar_Past_OrNotRolled()
    {
        var posted = await h.SeedEventAsync(72);
        h.SeedPost(new DiscordPostEntity { Id = posted.Id, AnnouncementMessageId = "900000000000000123", PostedAt = PostHarness.Now });
        var incomplete = await h.SeedEventAsync(80);
        h.SeedPost(new DiscordPostEntity { Id = incomplete.Id, AnnouncementMessageId = "900000000000000124" });
        await h.SeedEventAsync(24.99);
        await h.SeedEventAsync(7 * 24 + 0.01);
        await h.SeedEventAsync(-1);
        var empty = await h.SeedEventAsync(72, []);
        var atTheEdges = new[] { await h.SeedEventAsync(25), await h.SeedEventAsync(7 * 24) };

        // The two at the edges, and the incomplete one gets its poll (#318.1: Automation finishes an incomplete post).
        Assert.AreEqual(3, await h.Timer.RunOnceAsync(CancellationToken.None));

        CollectionAssert.AreEquivalent(new[] { posted.Id, incomplete.Id, atTheEdges[0].Id, atTheEdges[1].Id }, h.PostRows.Values.Select(r => r.Id).ToArray());
        Assert.AreEqual(2, Announcements());
        Assert.IsNotNull(h.Stored(incomplete.Id)!.PostedAt);
        var log = h.Logged();
        StringAssert.Contains(log, $"skipped Event {empty.Id}: its Selections are not rolled yet.");
        StringAssert.Contains(log, "it starts in under 25 hours.");
    }

    [TestMethod]
    public async Task ItPostsAtMostFivePerRun_SoonestFirst_AndTheRestNextRun()
    {
        var events = new List<Guid>();
        foreach (var hours in new[] { 100.0, 30, 90, 40, 80, 50, 70 })
            events.Add((await h.SeedEventAsync(hours)).Id);

        Assert.AreEqual(5, await h.Timer.RunOnceAsync(CancellationToken.None));
        CollectionAssert.AreEquivalent(new[] { events[1], events[3], events[5], events[6], events[4] }, h.PostRows.Keys.Select(Guid.Parse).ToArray());
        StringAssert.Contains(h.Logged(), "posted 5 Events this run; 2 more wait for the next runs.");

        Assert.AreEqual(2, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.HasCount(7, h.PostRows);
        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.AreEqual(7, Announcements());
    }

    [TestMethod]
    public async Task AFailedPost_IsLogged_WithoutTheToken_AndTheRunGoesOn()
    {
        var first = await h.SeedEventAsync(30);
        await h.SeedEventAsync(40);
        h.Discord.Reset(PostHarness.AnnouncementMessages)
            .Answer(PostHarness.AnnouncementMessages, System.Net.HttpStatusCode.Unauthorized)
            .Json(PostHarness.AnnouncementMessages, new { id = "900000000000000999" });

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        var log = h.Logged();
        StringAssert.Contains(log, $"did not post Event {first.Id} (Failed)");
        Assert.DoesNotContain(Token, log);
    }

    [TestMethod]
    public async Task ATokenStoreThatThrows_EndsTheRun_LoggingOnlyTheExceptionType()
    {
        await h.SeedEventAsync(72);
        h.Tokens.Failure = new InvalidOperationException($"vault said {Token}");

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));

        StringAssert.Contains(h.Logged(), "Discord Automation failed (InvalidOperationException).");
        Assert.DoesNotContain(Token, h.Logged());
        Assert.IsEmpty(h.Discord.Requests);
    }

    // #318.1: Automation finishes a post that was left incomplete (PostedAt null, nobody holding the claim).

    private const string KeptAnnouncement = "900000000000000500";

    private int Polls() => h.Discord.Count(PostHarness.PollMessages);

    private bool AnyWarning() => h.TimerLog.Entries.Concat(h.ServiceLog.Entries).Any(e => e.Level >= LogLevel.Warning);

    private async Task<EventEntity> SeedIncompleteAsync(double hoursAhead, string announcementId = "", DateTimeOffset? claimedAt = null)
    {
        var e = await h.SeedEventAsync(hoursAhead);
        h.SeedPost(new DiscordPostEntity
        {
            Id = e.Id, AnnouncementChannelId = announcementId.Length > 0 ? Announcement : "", AnnouncementMessageId = announcementId, ClaimedAt = claimedAt,
        });
        return e;
    }

    [TestMethod]
    public async Task AnIncompletePost_WithItsAnnouncementOnly_GetsOnlyItsPoll()
    {
        var e = await SeedIncompleteAsync(72, KeptAnnouncement);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.AreEqual(0, Announcements(), "the announcement already posted is not posted again");
        Assert.AreEqual(1, Polls());
        var row = h.Stored(e.Id)!;
        Assert.AreEqual(PostHarness.Now, row.PostedAt);
        Assert.AreEqual(KeptAnnouncement, row.AnnouncementMessageId);
        Assert.AreNotEqual("", row.PollMessageId);
        Assert.IsNull(row.ClaimedAt);
    }

    [TestMethod]
    public async Task AnIncompletePost_WithNoMessages_GetsTheFullPost()
    {
        var e = await SeedIncompleteAsync(72);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.AreEqual(DiscordPostPlan.Nonce(e.Id, 'a', 0), Assert.ContainsSingle(h.Sent(PostHarness.AnnouncementMessages)).GetProperty("nonce").GetString());
        Assert.AreEqual(1, Polls());
        var row = h.Stored(e.Id)!;
        Assert.AreEqual(PostHarness.Now, row.PostedAt);
        Assert.AreNotEqual("", row.AnnouncementMessageId);
        Assert.AreNotEqual("", row.PollMessageId);
    }

    [TestMethod]
    public async Task APollRefusedOnce_IsAddedByTheNextRun_AndTheAnnouncementIsPostedOnce()
    {
        var e = await h.SeedEventAsync(72);
        h.Discord.Reset(PostHarness.PollMessages).Answer(PostHarness.PollMessages, HttpStatusCode.InternalServerError);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        var half = h.Stored(e.Id)!;
        Assert.AreNotEqual("", half.AnnouncementMessageId);
        Assert.AreEqual(("", null, null), (half.PollMessageId, half.PostedAt, half.ClaimedAt));
        StringAssert.Contains(h.Logged(), $"did not post Event {e.Id} (Failed)");

        h.Discord.Reset(PostHarness.PollMessages).Json(PostHarness.PollMessages,
            new { id = "900000000000000777", poll = new { answers = new[] { new { answer_id = 1 }, new { answer_id = 2 }, new { answer_id = 3 } } } });
        h.Clock.Now = PostHarness.Now.AddMinutes(DiscordPostRules.AutomationEveryMinutes);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));
        var done = h.Stored(e.Id)!;
        Assert.AreEqual((half.AnnouncementMessageId, "900000000000000777"), (done.AnnouncementMessageId, done.PollMessageId));
        Assert.AreEqual(h.Clock.Now, done.PostedAt);
        Assert.AreEqual(1, Announcements(), "the announcement is posted exactly once in all");
        Assert.AreEqual(2, Polls());
    }

    [TestMethod]
    public async Task AnIncompletePostClaimedWithinTheStaleAge_IsSkippedWithoutAWarning_AnOlderClaim_IsRetried()
    {
        var e = await SeedIncompleteAsync(72, KeptAnnouncement, claimedAt: PostHarness.Now - DiscordPostService.StaleClaimAge + TimeSpan.FromSeconds(1));

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
        Assert.IsFalse(AnyWarning(), h.Logged());
        Assert.IsNull(h.Stored(e.Id)!.PostedAt);

        h.Clock.Now = PostHarness.Now.AddSeconds(2);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.AreEqual((0, 1), (Announcements(), Polls()));
        Assert.AreEqual(h.Clock.Now, h.Stored(e.Id)!.PostedAt);
    }

    [TestMethod]
    public async Task APostedRow_IsNeverTouched_WithAPoll_OrAnnouncementOnly()
    {
        var withPoll = await h.SeedEventAsync(72);
        h.SeedPost(new DiscordPostEntity
        {
            Id = withPoll.Id, AnnouncementChannelId = Announcement, AnnouncementMessageId = "900000000000000601",
            PollChannelId = Poll, PollMessageId = "900000000000000602", PostedAt = PostHarness.Now.AddHours(-1),
        });
        var announcementOnly = await h.SeedEventAsync(80);
        h.SeedPost(new DiscordPostEntity
        {
            Id = announcementOnly.Id, AnnouncementChannelId = Announcement, AnnouncementMessageId = "900000000000000603",
            PostedAt = PostHarness.Now.AddHours(-1), NoPollReason = "The Winner is already chosen, so there is no vote.",
        });
        var before = new[] { h.Stored(withPoll.Id)!.ETag, h.Stored(announcementOnly.Id)!.ETag };

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.IsEmpty(h.Discord.Requests);
        CollectionAssert.AreEqual(before, new[] { h.Stored(withPoll.Id)!.ETag, h.Stored(announcementOnly.Id)!.ETag }, "no write to either row");
        Assert.IsFalse(AnyWarning(), h.Logged());
    }

    [TestMethod]
    public async Task AnIncompletePost_OfAnEventPast_TooClose_TooFar_OrNotRolled_IsSkipped_AtTheEdgesRetried()
    {
        await SeedIncompleteAsync(-1, KeptAnnouncement);
        var tooClose = await SeedIncompleteAsync(24.99, KeptAnnouncement);
        await SeedIncompleteAsync(7 * 24 + 0.01, KeptAnnouncement);
        var empty = await h.SeedEventAsync(72, []);
        h.SeedPost(new DiscordPostEntity { Id = empty.Id });
        var atTheEdges = new[] { await SeedIncompleteAsync(25, KeptAnnouncement), await SeedIncompleteAsync(7 * 24, KeptAnnouncement) };

        Assert.AreEqual(2, await h.Timer.RunOnceAsync(CancellationToken.None));

        Assert.AreEqual((0, 2), (Announcements(), Polls()));
        CollectionAssert.AreEquivalent(atTheEdges.Select(e => e.Id).ToArray(), h.PostRows.Values.Where(r => r.PostedAt is not null).Select(r => r.Id).ToArray());
        var log = h.Logged();
        StringAssert.Contains(log, $"skipped Event {tooClose.Id}: it starts in under 25 hours.");
        StringAssert.Contains(log, $"skipped Event {empty.Id}: its Selections are not rolled yet.");
    }

    [TestMethod]
    public async Task MoreDueThanTheCap_PostsEventsWithNoRowBeforeRetries_SoonestFirstInEachGroup()
    {
        var retries = new List<EventEntity>();
        foreach (var hours in new[] { 50.0, 30, 40 })
            retries.Add(await SeedIncompleteAsync(hours));
        var fresh = new List<EventEntity>();
        foreach (var hours in new[] { 100.0, 60, 90, 70 })
            fresh.Add(await h.SeedEventAsync(hours));

        Assert.AreEqual(5, await h.Timer.RunOnceAsync(CancellationToken.None));

        string Nonce(EventEntity e) => DiscordPostPlan.Nonce(e.Id, 'a', 0);
        var order = new[] { fresh[1], fresh[3], fresh[2], fresh[0], retries[1] }.Select(Nonce).ToArray();
        CollectionAssert.AreEqual(order, h.Sent(PostHarness.AnnouncementMessages).Select(b => b.GetProperty("nonce").GetString()).ToArray());
        StringAssert.Contains(h.Logged(), "posted 5 Events this run; 2 more wait for the next runs.");

        Assert.AreEqual(2, await h.Timer.RunOnceAsync(CancellationToken.None));
        CollectionAssert.AreEqual(order.Concat(new[] { retries[2], retries[0] }.Select(Nonce)).ToArray(),
            h.Sent(PostHarness.AnnouncementMessages).Select(b => b.GetProperty("nonce").GetString()).ToArray());
        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
    }
}
