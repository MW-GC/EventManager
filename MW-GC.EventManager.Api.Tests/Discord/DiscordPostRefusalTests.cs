using System.Net;
using MW_GC.EventManager.API.Discord;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// When a post sends less, or nothing (#305): no poll for fewer than 2 Selections or a chosen Winner; nothing at all
/// for an Event too close (under 25 hours) or too far (past Discord's 768-hour poll) or already started, with no
/// token, or with a channel not saved. A refusal stores nothing and sends nothing.
/// </summary>
[TestClass]
public sealed class DiscordPostRefusalTests
{
    private readonly PostHarness h = new();

    [TestMethod]
    public async Task OneSelection_PostsTheAnnouncementOnly_AndSaysWhy()
    {
        var e = await h.SeedEventAsync(72, ("Kart", "Grand Prix"));

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(result));
        var post = PostResults.Body(result);
        Assert.AreEqual(DiscordPostPlan.FewerThanTwo, post.NoPollReason);
        Assert.AreEqual($"Posted the announcement. {DiscordPostPlan.FewerThanTwo}", post.Message);
        Assert.AreEqual((1, 0), (h.Discord.Count(PostHarness.AnnouncementMessages), h.Discord.Count(PostHarness.PollMessages)));
        Assert.IsNotNull(post.PostedAt, "announcement-only is a whole post");
        Assert.AreEqual(409, PostResults.Status(await h.PostAsync(e.Id)), "and is not posted again");
    }

    [TestMethod]
    public async Task AWinnerAlreadyChosen_PostsTheAnnouncementOnly_AndSaysWhy()
    {
        var e = await h.SeedEventAsync(72);
        e.WinnerActivityId = e.Selections[1].Activity.Id;
        await h.Events.UpdateAsync(e, Azure.ETag.All);

        var post = PostResults.Body(await h.PostAsync(e.Id));

        Assert.AreEqual(DiscordPostPlan.WinnerChosen, post.NoPollReason);
        Assert.AreEqual(0, h.Discord.Count(PostHarness.PollMessages));
        StringAssert.Contains(Assert.ContainsSingle(h.Sent(PostHarness.AnnouncementMessages)).GetProperty("content").GetString(), "Stock Battle 🏆 Winner");
    }

    [TestMethod]
    [DataRow(24.99, "The Event starts in 24 hours.", DisplayName = "24 h 59 min: under the minimum")]
    [DataRow(10.0, "The Event starts in 10 hours.", DisplayName = "10 hours")]
    [DataRow(0.5, "The Event starts in less than an hour.", DisplayName = "half an hour")]
    public async Task AnEventTooCloseForThePoll_PostsNothing_AndSaysHowClose(double hoursAhead, string start)
    {
        var e = await h.SeedEventAsync(hoursAhead);

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(422, PostResults.Status(result));
        Assert.AreEqual(start + " The vote closes 24 hours before the start and a Discord poll runs at least 1 hour, so the Event must be at least 25 hours away. Nothing was posted.",
            PostResults.Body(result).Message);
        Assert.IsEmpty(h.Discord.Requests);
        Assert.IsEmpty(h.PostRows);
    }

    [TestMethod]
    public async Task ExactlyTheMinimumLead_PostsAOneHourPoll()
    {
        var e = await h.SeedEventAsync(25);

        Assert.AreEqual(200, PostResults.Status(await h.PostAsync(e.Id)));
        Assert.AreEqual(1, Assert.ContainsSingle(h.Sent(PostHarness.PollMessages)).GetProperty("poll").GetProperty("duration").GetInt32());
    }

    [TestMethod]
    public async Task AnEventPastDiscordsLongestPoll_PostsNothing()
    {
        var e = await h.SeedEventAsync(793);

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(422, PostResults.Status(result));
        StringAssert.Contains(PostResults.Body(result).Message, "A Discord poll runs at most 768 hours (32 days), so post it once the Event is at most 792 hours away.");
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task AnEventThatStarted_PostsNothing_EvenWithOneSelection()
    {
        var e = await h.SeedEventAsync(-2, ("Kart", "Grand Prix"));

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(422, PostResults.Status(result));
        Assert.AreEqual("The Event has already started (2 hours ago). Nothing was posted.", PostResults.Body(result).Message);
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task NoToken_PostsNothing_AndSaysSo()
    {
        var e = await h.SeedEventAsync(72);
        h.Tokens.Token = null;

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual((422, DiscordPostService.NoToken), (PostResults.Status(result), PostResults.Body(result).Message));
        Assert.IsEmpty(h.Discord.Requests);
        Assert.IsEmpty(h.PostRows);
    }

    [TestMethod]
    [DataRow("", Poll, DisplayName = "no announcement channel")]
    [DataRow(Announcement, "", DisplayName = "no poll channel")]
    public async Task AChannelNotSaved_PostsNothing_AndSaysSo(string announcement, string poll)
    {
        var e = await h.SeedEventAsync(72);
        h.Settings(announcement, poll);

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual((422, DiscordPostService.NoChannels), (PostResults.Status(result), PostResults.Body(result).Message));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task NoSettingsRow_PostsNothing()
    {
        var e = await h.SeedEventAsync(72);
        h.SettingsRows.Clear();

        Assert.AreEqual(DiscordPostService.NoChannels, PostResults.Body(await h.PostAsync(e.Id)).Message);
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task DiscordRefusingThePayload_IsA502WithThe400Message_AndKeepsNothingPosted()
    {
        var e = await h.SeedEventAsync(72);
        h.Discord.Reset(PostHarness.AnnouncementMessages).Answer(PostHarness.AnnouncementMessages, HttpStatusCode.BadRequest, "{\"code\":50035}");

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(result));
        Assert.AreEqual("Nothing was posted: the announcement failed. Discord refused the announcement as invalid (HTTP 400). Nothing was posted for it.",
            PostResults.Body(result).Message);
    }

    [TestMethod]
    public async Task NoAnswerOrLog_EverCarriesTheToken()
    {
        var e = await h.SeedEventAsync(72);
        h.Discord.Reset(PostHarness.PollMessages).Answer(PostHarness.PollMessages, HttpStatusCode.Unauthorized);

        var failed = await h.PostAsync(e.Id);
        h.Tokens.Failure = new InvalidOperationException($"vault said {Token}");
        var broken = await h.PostAsync(e.Id);

        Assert.DoesNotContain(Token, PostResults.Json(failed));
        // A token store that throws is the shared failure mapping's 500, logged without the exception's text.
        Assert.AreEqual(500, PostResults.Status(broken));
        Assert.DoesNotContain(Token, PostResults.Json(broken));
        Assert.DoesNotContain(Token, h.Logged());
        Assert.IsNotEmpty(h.Discord.Requests);
        Assert.IsTrue(h.Discord.Requests.All(r => r.Authorization == $"Bot {Token}"), "the token is only ever the Authorization header");
        Assert.IsTrue(h.Discord.Requests.All(r => !r.Uri.ToString().Contains(Token) && (r.Body is null || !r.Body.Contains(Token))));
    }
}
