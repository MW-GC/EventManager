using Microsoft.AspNetCore.Http;
using static MW_GC.EventManager.Api.Tests.Series.SeriesHarness;

namespace MW_GC.EventManager.Api.Tests.Series;

/// <summary>
/// Writes that land while a Series edit runs (#204): the edit reads the Occurrences, then deletes or rewrites
/// them one by one. A cancel-one or an Event metrics save that lands in between must win: the cancelled
/// Occurrence never comes back, and the newly played one is never deleted or given a twin.
/// </summary>
[TestClass]
public sealed class SeriesRaceTests
{
    private readonly SeriesHarness h = new();

    [TestMethod]
    public async Task An_Occurrence_cancelled_during_a_following_edit_does_not_come_back_under_the_new_Series()
    {
        var (id, _, _) = await h.CreateAsync();
        var occurrences = await h.OccurrencesAsync(id);
        string? cancelled = null;
        // Right before the edit deletes its first moving Occurrence, an admin cancels another one.
        h.BeforeEventDelete = async rowKey =>
        {
            var victim = occurrences.Skip(3).First(o => o.Id.ToString("D") != rowKey);
            cancelled = Local(victim.Date);
            Assert.AreEqual(StatusCodes.Status204NoContent, ApiResults.Status(await h.EventApi.Delete(Bare(), victim.Id, default)));
        };

        var change = await h.EditAsync(id, Body(name: "Late night", first: "2027-03-25T19:00:00-05:00"),
            $"?scope=following&occurrence={occurrences[3].Id:D}");

        Assert.IsNotNull(cancelled);
        var moved = await h.OccurrencesAsync(change.NewSeries!.Id);
        CollectionAssert.DoesNotContain(Dates(moved), cancelled, string.Join(", ", Dates(moved)));
        Assert.HasCount(4, moved);
        var newSeries = (await h.SeriesAsync(change.NewSeries.Id))!;
        Assert.IsTrue(newSeries.Skipped.Any(k => Local(k) == cancelled), "the new Series records the cancelled key");
        // A later run of the new Series (a repeated edit) still does not make it.
        await h.EditAsync(change.NewSeries.Id, Body(name: "Later night", first: "2027-03-25T19:00:00-05:00"), "?scope=all");
        CollectionAssert.DoesNotContain(Dates(await h.OccurrencesAsync(change.NewSeries.Id)), cancelled);
    }

    [TestMethod]
    public async Task An_Occurrence_cancelled_during_an_all_edit_does_not_come_back()
    {
        var (id, _, _) = await h.CreateAsync();
        var occurrences = await h.OccurrencesAsync(id);
        string? cancelled = null;
        h.BeforeEventDelete = async rowKey =>
        {
            var victim = occurrences.First(o => o.Id.ToString("D") != rowKey);
            cancelled = Local(victim.Date)[..10];
            await h.EventApi.Delete(Bare(), victim.Id, default);
        };

        // A new time of day: every Occurrence is deleted and made again at 20:00.
        await h.EditAsync(id, Body(first: "2027-03-04T20:00:00-05:00"), "?scope=all");

        var dates = Dates(await h.OccurrencesAsync(id));
        Assert.IsNotNull(cancelled);
        Assert.IsFalse(dates.Any(d => d.StartsWith(cancelled, StringComparison.Ordinal)), string.Join(", ", dates));
        Assert.HasCount(7, dates);
    }

    [TestMethod]
    public async Task Event_metrics_saved_during_an_edit_keep_that_Occurrence_and_give_it_no_twin()
    {
        var (id, _, _) = await h.CreateAsync();
        var occurrences = await h.OccurrencesAsync(id);
        Guid? played = null;
        h.BeforeEventDelete = rowKey =>
        {
            // Another Occurrence the edit has not reached yet gets its Event metrics saved now.
            var target = occurrences.First(o => o.Id.ToString("D") != rowKey);
            played = target.Id;
            h.SeedMetrics(target.Id, attendees: 9);
            return Task.CompletedTask;
        };

        await h.EditAsync(id, Body(first: "2027-03-04T20:00:00-05:00"), "?scope=all");

        Assert.IsNotNull(played);
        var after = await h.OccurrencesAsync(id);
        var kept = after.Single(o => o.Id == played);
        Assert.AreEqual("19:00", Local(kept.Date)[11..16]);
        Assert.AreEqual(1, after.Count(o => Local(o.Date)[..10] == Local(kept.Date)[..10]), string.Join(", ", Dates(after)));
        Assert.IsTrue(h.Metrics.ContainsKey(played.Value.ToString("D")), "the metrics row is not deleted");
        Assert.HasCount(8, after);
    }

    [TestMethod]
    public async Task An_Occurrence_edited_by_hand_during_a_rename_keeps_its_change_and_its_key_is_recorded_as_skipped()
    {
        var byDate = new SeriesHarness { ListEventsByDate = true };
        var (id, _, _) = await byDate.CreateAsync();
        var sixth = (await byDate.OccurrencesAsync(id))[5];
        // Right before the rename rewrites its first Occurrence, an admin edits the sixth by hand.
        byDate.BeforeEventUpdate = async _ => await byDate.EditOneAsync(sixth, "Special");

        var change = await byDate.EditAsync(id, Body(name: "Game night"), "?scope=all");

        Assert.AreEqual(7, change.Updated);
        Assert.AreEqual("Special", (await byDate.EventsAsync()).Single(e => e.Id == sixth.Id).Name);
        CollectionAssert.Contains((await byDate.SeriesAsync(id))!.Skipped, sixth.OccurrenceKey!.Value);
    }

    [TestMethod]
    public async Task Event_metrics_saved_during_a_rename_keep_that_Occurrence_as_it_was()
    {
        var byDate = new SeriesHarness { ListEventsByDate = true };
        var (id, _, _) = await byDate.CreateAsync();
        var sixth = (await byDate.OccurrencesAsync(id))[5];
        // After the played check, right before the rename rewrites its first Occurrence, the sixth gets Event
        // metrics. Its row does not change, so only a re-read of its metrics can see it is played now.
        byDate.BeforeEventUpdate = _ =>
        {
            byDate.SeedMetrics(sixth.Id, attendees: 9);
            return Task.CompletedTask;
        };

        var change = await byDate.EditAsync(id, Body(name: "Game night"), "?scope=all");

        Assert.AreEqual(7, change.Updated);
        Assert.AreEqual("Thursday night", (await byDate.EventsAsync()).Single(e => e.Id == sixth.Id).Name);
    }

    [TestMethod]
    public async Task A_repeated_create_reads_the_Occurrences_before_the_Series_so_a_cancel_in_flight_is_not_made_again()
    {
        var key = Guid.NewGuid();
        var (id, _, _) = await h.CreateAsync(key: key);
        var third = (await h.OccurrencesAsync(id))[2];
        int SeriesReads() => h.SeriesTable.Invocations.Count(i => i.Method.Name == nameof(Azure.Data.Tables.TableClient.GetEntityAsync));
        var readsBefore = SeriesReads();
        int? seriesReadsBeforeOccurrences = null;
        // When the repeated create reads the Occurrences, record how many times it has read the Series so far, then an
        // admin cancels the third Occurrence: the cancel records the key on the Series and deletes the row.
        h.BeforeEventQuery = async () =>
        {
            seriesReadsBeforeOccurrences = SeriesReads() - readsBefore;
            Assert.AreEqual(StatusCodes.Status204NoContent, ApiResults.Status(await h.EventApi.Delete(Bare(), third.Id, default)));
        };

        var again = await h.SeriesApi.Create(Request(Body(), key: key), default);

        Assert.AreEqual(StatusCodes.Status200OK, ApiResults.Status(again));
        Assert.AreEqual(0, seriesReadsBeforeOccurrences, "the Occurrences are read before the stored Series");
        Assert.AreEqual(0, ApiResults.Value<MW_GC.EventManager.Shared.Requests.SeriesChange>(again).Created);
        CollectionAssert.Contains((await h.SeriesAsync(id))!.Skipped, third.OccurrenceKey!.Value);
        CollectionAssert.DoesNotContain(Dates(await h.OccurrencesAsync(id)), Local(third.Date));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("*")]
    public async Task An_edit_with_no_version_named_wins_over_a_cancel_that_lands_meanwhile_and_keeps_it(string? ifMatch)
    {
        var (id, _, _) = await h.CreateAsync();
        var third = (await h.OccurrencesAsync(id))[2];
        // After the edit has read the Series and before it reads the Occurrences, an admin cancels the third one:
        // the edit never sees that row, so only the Series' new skipped key keeps it from being made again.
        h.BeforeEventQuery = async () =>
            Assert.AreEqual(StatusCodes.Status204NoContent, ApiResults.Status(await h.EventApi.Delete(Bare(), third.Id, default)));

        var result = await h.SeriesApi.Update(Request(Body(name: "Game night"), ifMatch, "?scope=all"), id, default);

        Assert.AreEqual(StatusCodes.Status200OK, ApiResults.Status(result), result is Microsoft.AspNetCore.Mvc.ObjectResult o ? o.Value?.ToString() : null);
        var series = (await h.SeriesAsync(id))!;
        Assert.AreEqual("Game night", series.Name);
        CollectionAssert.Contains(series.Skipped, third.OccurrenceKey!.Value);
        var occurrences = await h.OccurrencesAsync(id);
        Assert.HasCount(7, occurrences);
        Assert.IsTrue(occurrences.All(o => o.Name == "Game night"), string.Join(", ", occurrences.Select(o => o.Name)));
    }
}
