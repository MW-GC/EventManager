using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Entities;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// An Event deleted while its post is being claimed (#305): the delete lands after the post read the Event but
/// before its claim was written, so the delete found no row to remove (or has not removed it yet). The post then
/// sends nothing, leaves no <c>DiscordPosts</c> row behind and answers EventNotFound, as for an Event that never was.
/// </summary>
[TestClass]
public sealed class DiscordPostEventDeletedTests
{
    private readonly PostHarness h = new();

    [TestMethod]
    public async Task AnEventDeletedBeforeTheClaimIsInserted_IsEventNotFound_SendsNothing_AndLeavesNoRow()
    {
        var e = await h.SeedEventAsync(72);
        var deleted = false;
        h.BeforePostWrite = kind =>
        {
            if (kind != "add" || deleted) return;
            deleted = true;
            // As the Event's delete does: the Event, then its post row (not there yet, so nothing is removed).
            h.Events.DeleteAsync(e.Id).GetAwaiter().GetResult();
            h.Posts.DeleteAsync(e.Id).GetAwaiter().GetResult();
        };

        var outcome = await h.Service.PostAsync(e.Id, replace: false, CancellationToken.None);

        Assert.IsTrue(deleted, "the Event was deleted between the read and the claim");
        Assert.AreEqual(DiscordPostResult.EventNotFound, outcome.Result, outcome.Message);
        Assert.IsNull(outcome.Post);
        Assert.IsEmpty(h.Discord.Requests, "nothing is sent to Discord");
        Assert.IsEmpty(h.PostRows, "no post row is left for an Event that is gone");
    }

    [TestMethod]
    public async Task AnEventDeletedBeforeAStaleClaimIsRetaken_IsEventNotFound_SendsNothing_AndLeavesNoRow()
    {
        var e = await h.SeedEventAsync(72);
        h.SeedPost(new DiscordPostEntity { Id = e.Id, ClaimedAt = PostHarness.Now - DiscordPostService.StaleClaimAge - TimeSpan.FromMinutes(1) });
        var deleted = false;
        h.BeforePostWrite = kind =>
        {
            if (kind != "update" || deleted) return;
            deleted = true;
            // The Event's delete has removed the Event and not yet its post row, so the retake still lands.
            h.Events.DeleteAsync(e.Id).GetAwaiter().GetResult();
        };

        var result = await h.PostAsync(e.Id);

        Assert.IsTrue(deleted, "the Event was deleted between the read and the claim");
        Assert.AreEqual(404, PostResults.Status(result));
        Assert.IsEmpty(h.Discord.Requests, "nothing is sent to Discord");
        Assert.IsEmpty(h.PostRows, "the retaken row is deleted with the Event");
    }

    [TestMethod]
    public async Task TheRowDeleteFailing_StillSendsNothing_IsEventNotFound_AndLogsAWarningWithTheEventIdOnly()
    {
        var e = await h.SeedEventAsync(72);
        h.BeforePostWrite = kind =>
        {
            if (kind == "add") h.Events.DeleteAsync(e.Id).GetAwaiter().GetResult();
            if (kind == "delete") throw new Azure.RequestFailedException(503, "The server is busy.", "ServerBusy", null);
        };

        var outcome = await h.Service.PostAsync(e.Id, replace: false, CancellationToken.None);

        Assert.AreEqual(DiscordPostResult.EventNotFound, outcome.Result, outcome.Message);
        Assert.IsEmpty(h.Discord.Requests, "nothing is sent to Discord");
        var warning = h.ServiceLog.Entries.Single(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        Assert.Contains(e.Id.ToString(), warning.Message);
        Assert.IsNull(warning.Exception);
        Assert.DoesNotContain("The server is busy", h.Logged(), "no exception text is logged");
    }
}
