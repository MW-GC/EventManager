using System.Net;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// Post again (replace), <c>?replace=true</c> (#305): the bot's old messages are deleted first (one already gone is
/// fine), then the Event is posted anew with new nonces and the row updated; a delete that fails stops the replace
/// before anything new is posted, so there are never two live posts. Also: deleting the Event deletes its row.
/// </summary>
[TestClass]
public sealed class DiscordPostReplaceTests
{
    private readonly PostHarness h = new();

    private async Task<(Guid EventId, string Announcement, string Poll)> PostedAsync()
    {
        var e = await h.SeedEventAsync(72);
        var post = PostResults.Body(await h.PostAsync(e.Id));
        return (e.Id, post.AnnouncementMessageId, post.PollMessageId);
    }

    [TestMethod]
    public async Task Replace_DeletesTheOldMessages_ThenPostsAnew_AndStoresTheNewIds()
    {
        var (id, oldAnnouncement, oldPoll) = await PostedAsync();
        h.Discord.Answer(PostHarness.Message(Poll, oldPoll), HttpStatusCode.NoContent, "")
            .Answer(PostHarness.Message(Announcement, oldAnnouncement), HttpStatusCode.NoContent, "");
        h.Clock.Now = PostHarness.Now.AddHours(1);

        var result = await h.PostAsync(id, replace: true);

        Assert.AreEqual(200, PostResults.Status(result), PostResults.Body(result).Message);
        var post = PostResults.Body(result);
        StringAssert.StartsWith(post.Message, "Replaced the Discord post.");
        Assert.AreNotEqual(oldAnnouncement, post.AnnouncementMessageId);
        Assert.AreNotEqual(oldPoll, post.PollMessageId);
        Assert.AreEqual(PostHarness.Now.AddHours(1), post.PostedAt);
        // Every delete before the first new create.
        var order = h.Discord.Requests.Skip(2).Select(r => $"{r.Method.Method} {r.Uri.AbsolutePath["/api/v10/".Length..]}").ToList();
        CollectionAssert.AreEqual(new[]
        {
            $"DELETE {PostHarness.Message(Poll, oldPoll)}", $"DELETE {PostHarness.Message(Announcement, oldAnnouncement)}",
            $"POST {PostHarness.AnnouncementMessages}", $"POST {PostHarness.PollMessages}",
        }, order);
        var stored = h.Stored(id)!;
        Assert.AreEqual((post.AnnouncementMessageId, post.PollMessageId, 1), (stored.AnnouncementMessageId, stored.PollMessageId, stored.Generation));
        // New nonces: the old ones would make Discord hand back the deleted messages within its window.
        CollectionAssert.AreEqual(new[] { DiscordPostPlan.Nonce(id, 'a', 0), DiscordPostPlan.Nonce(id, 'a', 1) },
            h.Sent(PostHarness.AnnouncementMessages).Select(b => b.GetProperty("nonce").GetString()).ToArray());
    }

    [TestMethod]
    public async Task Replace_WhenAnOldMessageIsAlreadyGone_StillPostsAnew()
    {
        var (id, oldAnnouncement, _) = await PostedAsync();
        // The poll's delete is not answered: the fake's 404, as for a message someone deleted by hand.
        h.Discord.Answer(PostHarness.Message(Announcement, oldAnnouncement), HttpStatusCode.NoContent, "");

        var result = await h.PostAsync(id, replace: true);

        Assert.AreEqual(200, PostResults.Status(result), PostResults.Body(result).Message);
        Assert.AreEqual(2, h.Discord.Count(PostHarness.PollMessages));
    }

    [TestMethod]
    public async Task Replace_WhenAnOldMessageCannotBeDeleted_PostsNothingNew_AndKeepsWhatIsStillPosted()
    {
        var (id, oldAnnouncement, oldPoll) = await PostedAsync();
        h.Discord.Answer(PostHarness.Message(Poll, oldPoll), HttpStatusCode.NoContent, "")
            .Answer(PostHarness.Message(Announcement, oldAnnouncement), HttpStatusCode.Forbidden);

        var result = await h.PostAsync(id, replace: true);

        Assert.AreEqual(502, PostResults.Status(result));
        StringAssert.StartsWith(PostResults.Body(result).Message, "The old announcement could not be deleted, so nothing new was posted.");
        Assert.AreEqual(1, h.Discord.Count(PostHarness.AnnouncementMessages), "no second announcement");
        Assert.AreEqual(1, h.Discord.Count(PostHarness.PollMessages), "no second poll");
        var stored = h.Stored(id)!;
        Assert.AreEqual((oldAnnouncement, "", null), (stored.AnnouncementMessageId, stored.PollMessageId, stored.PostedAt));
        Assert.IsNull(stored.ClaimedAt);
    }

    [TestMethod]
    public async Task Replace_WithNothingPosted_IsAFirstPost()
    {
        var e = await h.SeedEventAsync(72);

        var result = await h.PostAsync(e.Id, replace: true);

        Assert.AreEqual(200, PostResults.Status(result));
        Assert.IsFalse(PostResults.Body(result).Message.StartsWith("Replaced"), PostResults.Body(result).Message);
        Assert.IsFalse(h.Discord.Requests.Any(r => r.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task Replace_OfAnEventNowTooClose_DeletesNothing_AndPostsNothing()
    {
        var (id, _, _) = await PostedAsync();
        h.Clock.Now = PostHarness.Now.AddHours(60);

        var result = await h.PostAsync(id, replace: true);

        Assert.AreEqual(422, PostResults.Status(result));
        Assert.AreEqual(2, h.Discord.Requests.Count, "only the first post's two creates");
        Assert.IsNotNull(h.Stored(id)!.PostedAt, "the post stays as it was");
    }

    [TestMethod]
    public async Task DeletingTheEvent_DeletesItsDiscordPostRow_AndLeavesTheMessages()
    {
        var harness = new LibraryHarness();
        var e = new Shared.Entities.EventEntity { Name = "Night", Date = PostHarness.Now, Selections = [] };
        harness.Events[e.RowKey] = new Azure.Data.Tables.TableEntity(TableNames.EventPartition, e.RowKey) { ["Name"] = "Night", ["Date"] = PostHarness.Now };
        harness.DiscordPosts[e.RowKey] = new Azure.Data.Tables.TableEntity(TableNames.DiscordPostPartition, e.RowKey) { ["AnnouncementMessageId"] = "900000000000000001" };
        var other = Guid.NewGuid().ToString("D");
        harness.DiscordPosts[other] = new Azure.Data.Tables.TableEntity(TableNames.DiscordPostPartition, other);

        var result = await harness.EventApi.Delete(TestRequests.Empty(), e.Id, CancellationToken.None);

        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.NoContentResult>(result);
        CollectionAssert.AreEqual(new[] { other }, harness.DiscordPosts.Keys.ToArray(), "only the deleted Event's row goes");
    }

    [TestMethod]
    public async Task ARetriedEventDelete_StillDeletesTheRowAnInterruptedOneLeft()
    {
        var harness = new LibraryHarness();
        var id = Guid.NewGuid();
        harness.DiscordPosts[id.ToString("D")] = new Azure.Data.Tables.TableEntity(TableNames.DiscordPostPartition, id.ToString("D"));

        var result = await harness.EventApi.Delete(TestRequests.Empty(), id, CancellationToken.None);

        Assert.IsInstanceOfType<Microsoft.AspNetCore.Mvc.NoContentResult>(result);
        Assert.IsEmpty(harness.DiscordPosts);
    }
}
