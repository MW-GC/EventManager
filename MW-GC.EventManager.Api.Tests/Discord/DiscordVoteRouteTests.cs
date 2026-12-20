using System.Net;
using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// <c>POST api/events/{id}/discord-post/close</c> (#306): each answer with its body (200 closed, 409 closed before,
/// 404 nothing to find, 422 nothing to close, 502 Discord refused), and no token text in any body or log line.
/// </summary>
[TestClass]
public sealed class DiscordVoteRouteTests
{
    private readonly VoteHarness h = new();

    private void NoTokenAnywhere(Microsoft.AspNetCore.Mvc.IActionResult result)
    {
        Assert.DoesNotContain(Token, PostResults.Json(result));
        Assert.DoesNotContain(Token, h.Logged());
    }

    [TestMethod]
    public void TheRoute_IsAPostUnderTheEventsDiscordPost()
    {
        var trigger = typeof(DiscordVoteFunctions).GetMethod(nameof(DiscordVoteFunctions.Close))!.GetParameters()
            .Select(p => p.GetCustomAttribute<HttpTriggerAttribute>()).Single(a => a is not null)!;
        Assert.AreEqual(("events/{id:guid}/discord-post/close", "post"), (trigger.Route, Assert.ContainsSingle(trigger.Methods!)));
    }

    [TestMethod]
    public async Task Closed_Is200_WithTheStoredResult()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(3, 4), (9, 1)]);

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(result));
        var body = PostResults.Body(result);
        Assert.AreEqual((e.Id, PostHarness.Now, e.Selections[1].Activity.Id, "Brawl: Stock Battle", 4, ""),
            (body.EventId, body.ClosedAt, body.WinnerActivityId, body.WinnerName, body.WinnerVotes, body.ResultNote));
        Assert.AreEqual(h.Row(e.Id).ResultMessageId, body.ResultMessageId);
        Assert.AreEqual("The vote is closed: Brawl: Stock Battle wins (4 votes).", body.Message);
        NoTokenAnywhere(result);
    }

    [TestMethod]
    public async Task NoVotes_Is200_WithTheNoVotesNote()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([]);

        var body = PostResults.Body(await h.CloseAsync(e.Id));

        Assert.AreEqual(("The vote is closed. Nobody voted. Pick the winner by hand.", "Nobody voted. Pick the winner by hand.", (Guid?)null, ""),
            (body.Message, body.ResultNote, body.WinnerActivityId, body.WinnerName));
    }

    [TestMethod]
    public async Task StillCounting_Is409_WithTheMessage()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 1)], finalized: false);

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(409, PostResults.Status(result));
        Assert.AreEqual("Discord is still counting. Try again in a minute.", PostResults.Body(result).Message);
        Assert.IsNull(PostResults.Body(result).ClosedAt);
    }

    [TestMethod]
    public async Task NoEvent_OrNothingPosted_Is404()
    {
        var missing = await h.CloseAsync(Guid.NewGuid());
        Assert.AreEqual((404, DiscordVoteService.NoEvent), (PostResults.Status(missing), PostResults.Body(missing).Message));

        var e = await h.Post.SeedEventAsync(20);
        var unposted = await h.CloseAsync(e.Id);
        Assert.AreEqual((404, DiscordVoteService.NothingPosted), (PostResults.Status(unposted), PostResults.Body(unposted).Message));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task NoToken_Is422_AndNothingIsSent()
    {
        var e = await h.SeedPolledAsync();
        h.Post.Tokens.Token = null;

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual((422, DiscordVoteService.NoToken), (PostResults.Status(result), PostResults.Body(result).Message));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task AnAnnouncementOnlyPost_Is422_NoPoll_AndAPollNotPostedYet_Is422_PollNotPosted()
    {
        var onlyAnnouncement = await h.Post.SeedEventAsync(20);
        h.Post.SeedPost(new DiscordPostEntity
        {
            Id = onlyAnnouncement.Id, AnnouncementChannelId = Announcement, AnnouncementMessageId = "900000000000000401", PostedAt = PostHarness.Now,
            NoPollReason = "The Event already has a Winner, so there is no vote: only the announcement is posted.",
        });
        var halfPosted = await h.Post.SeedEventAsync(40);
        h.Post.SeedPost(new DiscordPostEntity { Id = halfPosted.Id, AnnouncementChannelId = Announcement, AnnouncementMessageId = "900000000000000402" });

        var noPoll = await h.CloseAsync(onlyAnnouncement.Id);
        var notYet = await h.CloseAsync(halfPosted.Id);

        Assert.AreEqual((422, DiscordVoteService.NoPoll), (PostResults.Status(noPoll), PostResults.Body(noPoll).Message));
        Assert.AreEqual((422, DiscordVoteService.PollNotPosted), (PostResults.Status(notYet), PostResults.Body(notYet).Message));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Forbidden, "The bot may not read the vote (403). Give it View Channel and Read Message History in the poll channel. Nothing was picked.")]
    [DataRow(HttpStatusCode.NotFound, "Discord found no vote message (404): it was deleted, or the bot cannot see the poll channel. Nothing was picked.")]
    [DataRow(HttpStatusCode.Unauthorized, "The vote could not be read from Discord. Discord rejected the bot token (401). Paste the current token from the Developer Portal. Nothing was picked.")]
    public async Task DiscordRefusingTheRead_Is502_AndNothingIsPicked(HttpStatusCode status, string message)
    {
        var e = await h.SeedPolledAsync();
        h.Discord.Answer(VoteHarness.MessagePath(), status);

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual((502, message), (PostResults.Status(result), PostResults.Body(result).Message));
        Assert.IsNull(h.Row(e.Id).PickedActivityId);
        NoTokenAnywhere(result);
    }

    [TestMethod]
    public async Task DiscordRefusingTheEnd_Is502_AndNothingIsPicked()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 1)], endedMinutesAgo: -60);
        h.Discord.Reset(VoteHarness.ExpirePath()).Throws(VoteHarness.ExpirePath());

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(result));
        Assert.AreEqual("The vote could not be ended in Discord. Could not reach Discord. Try again shortly. Nothing was picked.", PostResults.Body(result).Message);
        Assert.IsNull(h.Event(e.Id).WinnerActivityId);
        NoTokenAnywhere(result);
    }

    [TestMethod]
    public async Task DiscordRefusingTheResultPost_Is502_SaysTheWinnerIsSet_AndTheBodyShowsWhatWasDone()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 3)]);
        h.Discord.Reset(PostHarness.PollMessages).Answer(PostHarness.PollMessages, HttpStatusCode.Forbidden);

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(result));
        var body = PostResults.Body(result);
        Assert.AreEqual("The Winner is set, but the result message could not be posted. The bot may not post the result message (403). " +
            "Give it View Channel, Send Messages and Send Polls in that channel. Close the vote again to post it.", body.Message);
        Assert.AreEqual((e.Selections[0].Activity.Id, (DateTimeOffset?)null), (body.WinnerActivityId, body.ClosedAt));
        Assert.AreEqual(e.Selections[0].Activity.Id, h.Event(e.Id).WinnerActivityId);
        var warning = h.ServiceLog.Entries.Single(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.AreEqual($"Closing the Discord vote of Event {e.Id} failed (MissingAccess).", warning.Message);
        NoTokenAnywhere(result);
    }

    [TestMethod]
    public async Task ATokenStoreThatThrows_Is500ByTheSharedMapping_WithoutItsText()
    {
        var e = await h.SeedPolledAsync();
        h.Post.Tokens.Failure = new InvalidOperationException($"vault said {Token}");

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(500, PostResults.Status(result));
        NoTokenAnywhere(result);
    }
}
