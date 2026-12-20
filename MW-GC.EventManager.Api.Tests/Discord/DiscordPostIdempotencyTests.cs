using System.Net;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// No double post (#305): a second press, two presses at once, the button racing the timer, a claim left by a caller
/// that died, a failure halfway (the retry posts only the missing part), and the 409 that says what is posted.
/// </summary>
[TestClass]
public sealed class DiscordPostIdempotencyTests
{
    private readonly PostHarness h = new();

    private int Creates() => h.Discord.Count(PostHarness.AnnouncementMessages) + h.Discord.Count(PostHarness.PollMessages);

    [TestMethod]
    public async Task ASecondPost_IsA409ThatSaysWhatIsPosted_AndSendsNothing()
    {
        var e = await h.SeedEventAsync(72);
        var first = PostResults.Body(await h.PostAsync(e.Id));

        var second = await h.PostAsync(e.Id);

        Assert.AreEqual(409, PostResults.Status(second));
        var body = PostResults.Body(second);
        Assert.AreEqual((first.AnnouncementMessageId, first.PollMessageId), (body.AnnouncementMessageId, body.PollMessageId));
        Assert.AreEqual((Announcement, Poll), (body.AnnouncementChannelId, body.PollChannelId));
        Assert.AreEqual(PostHarness.Now, body.PostedAt);
        Assert.AreEqual("This Event is already posted to Discord (on 2027-03-01 12:00 UTC). Use Post again (replace) to post it anew.", body.Message);
        Assert.AreEqual(2, Creates(), "one announcement and one poll in all");
    }

    [TestMethod]
    public async Task TwoPostsAtOnce_PostOnce_TheOtherIsA409InProgress()
    {
        var e = await h.SeedEventAsync(72);
        var held = h.Discord.Hold(PostHarness.AnnouncementMessages);

        var first = h.PostAsync(e.Id);
        await held.Arrived.Task;
        var second = await h.PostAsync(e.Id);
        held.Release.SetResult();

        Assert.AreEqual(200, PostResults.Status(await first));
        Assert.AreEqual(409, PostResults.Status(second));
        Assert.AreEqual(DiscordPostService.InProgressMessage, PostResults.Body(second).Message);
        Assert.AreEqual(2, Creates());
    }

    [TestMethod]
    public async Task TheButtonAndTheTimerAtOnce_PostOnce()
    {
        h.Settings(automation: true);
        var e = await h.SeedEventAsync(72);
        var held = h.Discord.Hold(PostHarness.AnnouncementMessages);

        var button = h.PostAsync(e.Id);
        await held.Arrived.Task;
        var timerPosted = await h.Timer.RunOnceAsync(CancellationToken.None);
        held.Release.SetResult();

        Assert.AreEqual(200, PostResults.Status(await button));
        Assert.AreEqual(0, timerPosted);
        Assert.AreEqual(1, h.Discord.Count(PostHarness.AnnouncementMessages));
        Assert.AreEqual(1, h.Discord.Count(PostHarness.PollMessages));
    }

    // Both read "no row", then both try to insert it: the insert decides, and the loser posts nothing.
    [TestMethod]
    public async Task TwoCallersThatBothSawNoRow_OnlyTheOneWhoseInsertWins_Posts()
    {
        var e = await h.SeedEventAsync(72);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        h.BeforePostWrite = kind =>
        {
            if (kind != "add") return;
            // The first insert waits until the second caller has read the table too.
            if (Interlocked.Increment(ref waiting) == 1) gate.Task.Wait(TimeSpan.FromSeconds(5));
        };

        var first = Task.Run(() => h.PostAsync(e.Id));
        SpinWait.SpinUntil(() => Volatile.Read(ref waiting) == 1, TimeSpan.FromSeconds(5));
        var second = Task.Run(() => h.PostAsync(e.Id));
        SpinWait.SpinUntil(() => Volatile.Read(ref waiting) == 2, TimeSpan.FromSeconds(5));
        gate.SetResult();

        var statuses = new[] { PostResults.Status(await first), PostResults.Status(await second) }.Order().ToArray();
        CollectionAssert.AreEqual(new[] { 200, 409 }, statuses);
        Assert.AreEqual(2, Creates());
    }

    [TestMethod]
    public async Task AFreshClaim_IsNotRetaken_AStaleOne_Is()
    {
        var e = await h.SeedEventAsync(72);
        h.SeedPost(new DiscordPostEntity { Id = e.Id, ClaimedAt = PostHarness.Now.AddMinutes(-4).AddSeconds(-59) });

        Assert.AreEqual(409, PostResults.Status(await h.PostAsync(e.Id)));
        Assert.AreEqual(0, Creates());

        h.Clock.Now = PostHarness.Now.AddSeconds(1);
        var retaken = await h.PostAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(retaken), PostResults.Body(retaken).Message);
        Assert.AreEqual(TimeSpan.FromMinutes(5), DiscordPostService.StaleClaimAge);
        Assert.AreEqual(2, Creates());
        Assert.IsNull(h.Stored(e.Id)!.ClaimedAt, "the finished post gives the claim up");
    }

    [TestMethod]
    public async Task ThePollFailing_KeepsTheAnnouncement_AndTheRetryPostsOnlyThePoll()
    {
        var e = await h.SeedEventAsync(72);
        h.Discord.Reset(PostHarness.PollMessages).Answer(PostHarness.PollMessages, HttpStatusCode.InternalServerError);

        var failed = await h.PostAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(failed));
        var kept = PostResults.Body(failed);
        Assert.AreEqual("The announcement is posted, but the poll is not. Discord had a problem (HTTP 500). Try again shortly. Post again to add the poll.", kept.Message);
        Assert.AreEqual(("900000000000000001", ""), (kept.AnnouncementMessageId, kept.PollMessageId));
        Assert.IsNull(kept.PostedAt);
        var row = h.Stored(e.Id)!;
        Assert.IsNull(row.ClaimedAt, "a failure gives the claim up, so a retry need not wait");

        h.Discord.Reset(PostHarness.PollMessages).Generate(PostHarness.PollMessages, _ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"900000000000000777\",\"poll\":{\"answers\":[{\"answer_id\":1},{\"answer_id\":2},{\"answer_id\":3}]}}") });
        var retried = await h.PostAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(retried), PostResults.Body(retried).Message);
        Assert.AreEqual(1, h.Discord.Count(PostHarness.AnnouncementMessages), "the announcement is not posted twice");
        Assert.AreEqual(2, h.Discord.Count(PostHarness.PollMessages));
        Assert.AreEqual(("900000000000000001", "900000000000000777"), (h.Stored(e.Id)!.AnnouncementMessageId, h.Stored(e.Id)!.PollMessageId));
        // The same nonce again: Discord would hand back a poll it did create before an answer was lost.
        CollectionAssert.AreEqual(new[] { DiscordPostPlan.Nonce(e.Id, 'p', 0), DiscordPostPlan.Nonce(e.Id, 'p', 0) },
            h.Sent(PostHarness.PollMessages).Select(b => b.GetProperty("nonce").GetString()).ToArray());
    }

    [TestMethod]
    public async Task TheAnnouncementFailing_PostsNothing_StoresNoIds_AndTheRetryPostsBoth()
    {
        var e = await h.SeedEventAsync(72);
        h.Discord.Reset(PostHarness.AnnouncementMessages).Answer(PostHarness.AnnouncementMessages, HttpStatusCode.Forbidden);

        var failed = await h.PostAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(failed));
        Assert.AreEqual("Nothing was posted: the announcement failed. The bot may not post the announcement (403). Give it View Channel, Send Messages and Send Polls in that channel.",
            PostResults.Body(failed).Message);
        Assert.AreEqual(0, h.Discord.Count(PostHarness.PollMessages));
        Assert.AreEqual(404, PostResults.Status(await h.GetAsync(e.Id)), "nothing is posted, so nothing to show");

        h.Discord.Reset(PostHarness.AnnouncementMessages).Json(PostHarness.AnnouncementMessages, new { id = "900000000000000555" });
        Assert.AreEqual(200, PostResults.Status(await h.PostAsync(e.Id)));
        Assert.AreEqual(1, h.Discord.Count(PostHarness.PollMessages));
    }

    [TestMethod]
    public async Task TheGetRoute_Is404WithNoPost_And200WithTheStoredPost()
    {
        var e = await h.SeedEventAsync(72);
        Assert.AreEqual(404, PostResults.Status(await h.GetAsync(e.Id)));

        await h.PostAsync(e.Id);
        var read = await h.GetAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(read));
        var post = PostResults.Body(read);
        Assert.AreEqual(e.Id, post.EventId);
        Assert.AreEqual("Posted to Discord on 2027-03-01 12:00 UTC.", post.Message);
        Assert.HasCount(3, post.Answers);
    }

    [TestMethod]
    public async Task NoEvent_Is404_AndNothingIsSentOrStored()
    {
        var result = await h.PostAsync(Guid.NewGuid());

        Assert.AreEqual(404, PostResults.Status(result));
        Assert.IsEmpty(h.Discord.Requests);
        Assert.IsEmpty(h.PostRows);
    }
}
