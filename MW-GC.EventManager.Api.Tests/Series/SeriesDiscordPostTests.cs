using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using MW_GC.EventManager.API.Services;
using static MW_GC.EventManager.Api.Tests.Series.SeriesHarness;
using static MW_GC.EventManager.Api.Tests.Series.SeriesTestSupport;

namespace MW_GC.EventManager.Api.Tests.Series;

/// <summary>
/// An Occurrence's <c>DiscordPosts</c> row (#305, ADR 0001) goes with it when a Series cancel or edit deletes it, as
/// it does when one Event is deleted. An Occurrence id is derived from its Series and key, so one made again on the
/// same key gets the same id: a row left behind would read as "already posted" and the new one would never be posted.
/// The row of an Occurrence the change keeps (past, played, or for an edit Modified) stays.
/// </summary>
[TestClass]
public sealed class SeriesDiscordPostTests
{
    private const string All = "?scope=all";
    private readonly SeriesHarness h = new();

    // A posted Occurrence's row, as #305 writes it.
    private void SeedPost(Guid eventId)
    {
        var id = eventId.ToString("D");
        h.DiscordPosts[id] = new TableEntity(TableNames.DiscordPostPartition, id)
        {
            ["AnnouncementMessageId"] = "900000000000000001", ["PostedAt"] = h.Clock.Now, ETag = TableMocks.NextETag(),
        };
    }

    private bool HasPost(Guid eventId) => h.DiscordPosts.ContainsKey(eventId.ToString("D"));

    [TestMethod]
    public async Task CancellingASeries_DeletesTheDiscordPostRowsOfTheOccurrencesItDeletes_AndKeepsThoseOfPastAndPlayedOnes()
    {
        var (id, _, _) = await h.CreateAsync();
        var o = await h.OccurrencesAsync(id);
        var (past, played, plain) = (o[0], o[2], o[3]);
        var modified = await h.EditOneAsync(o[4], "Special");
        h.MakePlayed(played.Id, "winner");
        foreach (var e in new[] { past, played, plain, modified }) SeedPost(e.Id);
        h.Clock.Now = At("2027-03-08T12:00:00-05:00");

        Assert.AreEqual(StatusCodes.Status204NoContent, ApiResults.Status(await h.SeriesApi.Delete(Bare(query: All), id, default)));

        var left = (await h.EventsAsync()).Select(e => e.Id).ToHashSet();
        CollectionAssert.AreEquivalent(new[] { past.Id, played.Id }, left.ToArray());
        Assert.IsTrue(HasPost(past.Id), "a past Occurrence stays, and so does its post row");
        Assert.IsTrue(HasPost(played.Id), "a played Occurrence stays, and so does its post row");
        Assert.IsFalse(HasPost(plain.Id), "a deleted Occurrence's post row goes with it");
        Assert.IsFalse(HasPost(modified.Id), "a Modified future Occurrence goes with its Series, and so does its post row");
    }

    [TestMethod]
    public async Task ASeriesEditThatDeletesAnOccurrence_DeletesItsDiscordPostRow_AndKeepsThoseOfPastPlayedAndModifiedOnes()
    {
        var (id, _, _) = await h.CreateAsync();
        var o = await h.OccurrencesAsync(id);
        var (past, played, plain) = (o[0], o[2], o[3]);
        var modified = await h.EditOneAsync(o[4], "Special");
        h.MakePlayed(played.Id, "metrics");
        foreach (var e in new[] { past, played, plain, modified }) SeedPost(e.Id);
        h.Clock.Now = At("2027-03-08T12:00:00-05:00");

        // A new time of day: every Occurrence the edit may change is deleted and made again at 20:00.
        var change = await h.EditAsync(id, Body(first: "2027-03-04T20:00:00-05:00"), All);

        Assert.IsTrue(change.Deleted > 0, $"the edit deleted {change.Deleted} Occurrences");
        var left = (await h.EventsAsync()).Select(e => e.Id).ToHashSet();
        Assert.IsFalse(left.Contains(plain.Id), "the edit deleted this Occurrence");
        Assert.IsTrue(new[] { past.Id, played.Id, modified.Id }.All(left.Contains), "the edit keeps past, played and Modified Occurrences");
        Assert.IsTrue(HasPost(past.Id), "a past Occurrence's post row stays");
        Assert.IsTrue(HasPost(played.Id), "a played Occurrence's post row stays");
        Assert.IsTrue(HasPost(modified.Id), "a Modified Occurrence's post row stays");
        Assert.IsFalse(HasPost(plain.Id), "a deleted Occurrence's post row goes with it");
    }
}
