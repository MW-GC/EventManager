using System.Text.Json;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// What a post of an Event sends to Discord (#305), read from the requests the fake Discord received: the
/// announcement, the poll (question, answers in slot order, duration, layout), the nonces and allowed_mentions, and
/// the caps. Every expected value is written out by hand. <see cref="PostHarness.Now"/> is 2027-03-01 12:00 UTC.
/// </summary>
[TestClass]
public sealed class DiscordPostPayloadTests
{
    private readonly PostHarness h = new();

    [TestMethod]
    public async Task APost_SendsTheAnnouncement_ThenThePoll_EachToItsOwnChannel()
    {
        var e = await h.SeedEventAsync(72);

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(result), PostResults.Body(result).Message);
        var announcement = Assert.ContainsSingle(h.Sent(PostHarness.AnnouncementMessages));
        // 2027-03-04 12:00 UTC is UNIX second 1804161600.
        Assert.AreEqual("**Game night**\n<t:1804161600:F>\n- Kart: Grand Prix\n- Brawl: Stock Battle\n- Puzzle: Tiles",
            announcement.GetProperty("content").GetString());
        Assert.IsFalse(announcement.TryGetProperty("poll", out _), "the announcement carries no poll");
        var poll = Assert.ContainsSingle(h.Sent(PostHarness.PollMessages));
        Assert.IsFalse(poll.TryGetProperty("content", out _), "the poll message is the poll alone");
        CollectionAssert.AreEqual(new[] { "POST", "POST" }, h.Discord.Requests.Select(r => r.Method.Method).ToArray());
        Assert.IsTrue(h.Discord.Requests[0].Uri.AbsolutePath.EndsWith($"/channels/{Announcement}/messages"), "announcement first");
    }

    [TestMethod]
    public async Task ThePoll_HasOneAnswerPerSelectionInSlotOrder_WithTheGameAndActivityName()
    {
        var e = await h.SeedEventAsync(72, ("Zeta", "Last"), ("Alpha", "First"), ("Mid", "Middle"), ("Beta", "Second"));

        await h.PostAsync(e.Id);

        var poll = Assert.ContainsSingle(h.Sent(PostHarness.PollMessages)).GetProperty("poll");
        CollectionAssert.AreEqual(new[] { "Zeta: Last", "Alpha: First", "Mid: Middle", "Beta: Second" },
            poll.GetProperty("answers").EnumerateArray().Select(a => a.GetProperty("poll_media").GetProperty("text").GetString()).ToArray());
        Assert.AreEqual("Vote: what do we play at Game night?", poll.GetProperty("question").GetProperty("text").GetString());
        Assert.AreEqual(1, poll.GetProperty("layout_type").GetInt32());
        Assert.IsFalse(poll.GetProperty("allow_multiselect").GetBoolean());
    }

    [TestMethod]
    public async Task TheAnswerMap_StoresDiscordsAnswerIds_AgainstTheSelectionsActivities_InSlotOrder()
    {
        var e = await h.SeedEventAsync(72);
        h.AnswerIds = [7, 3, 9];

        await h.PostAsync(e.Id);

        var stored = h.Stored(e.Id)!;
        CollectionAssert.AreEqual(new[]
        {
            new DiscordPollAnswer(7, e.Selections[0].Activity.Id),
            new DiscordPollAnswer(3, e.Selections[1].Activity.Id),
            new DiscordPollAnswer(9, e.Selections[2].Activity.Id),
        }, stored.Answers());
        StringAssert.Contains(stored.PollAnswers, $"\"answerId\":7,\"activityId\":\"{e.Selections[0].Activity.Id}\"");
    }

    [TestMethod]
    [DataRow(72.0, 48, DisplayName = "3 days: 72 - 24")]
    [DataRow(72.99, 48, DisplayName = "72 h 59 min: whole hours only")]
    [DataRow(25.0, 1, DisplayName = "exactly the minimum lead: a 1-hour poll")]
    [DataRow(792.0, 768, DisplayName = "exactly Discord's maximum: 768 hours")]
    public async Task TheDuration_RunsUntil24HoursBeforeTheStart_InWholeHours(double hoursAhead, int duration)
    {
        var e = await h.SeedEventAsync(hoursAhead);

        var result = await h.PostAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(result), PostResults.Body(result).Message);
        Assert.AreEqual(duration, Assert.ContainsSingle(h.Sent(PostHarness.PollMessages)).GetProperty("poll").GetProperty("duration").GetInt32());
    }

    [TestMethod]
    public async Task EveryMessage_SendsAllowedMentionsWithAnEmptyParseList_SoNoNamePingsAnyone()
    {
        var e = await h.SeedEventAsync(72, ("@everyone", "@here"), ("Brawl", "<@123456789012345678>"));
        e.Name = "@everyone night";
        await h.Events.UpdateAsync(e, Azure.ETag.All);

        await h.PostAsync(e.Id);

        var sent = h.Sent(PostHarness.AnnouncementMessages).Concat(h.Sent(PostHarness.PollMessages)).ToList();
        Assert.HasCount(2, sent);
        foreach (var body in sent)
            Assert.AreEqual("{\"parse\":[]}", body.GetProperty("allowed_mentions").GetRawText());
    }

    [TestMethod]
    public async Task EveryMessage_CarriesAnEnforcedNonce_FromTheEventAndThePart_AtMost25Characters()
    {
        var e = await h.SeedEventAsync(72);

        await h.PostAsync(e.Id);

        var announcement = Assert.ContainsSingle(h.Sent(PostHarness.AnnouncementMessages));
        var poll = Assert.ContainsSingle(h.Sent(PostHarness.PollMessages));
        Assert.IsTrue(announcement.GetProperty("enforce_nonce").GetBoolean());
        Assert.IsTrue(poll.GetProperty("enforce_nonce").GetBoolean());
        var a = announcement.GetProperty("nonce").GetString()!;
        var p = poll.GetProperty("nonce").GetString()!;
        Assert.AreEqual(DiscordPostPlan.Nonce(e.Id, 'a', 0), a);
        Assert.AreEqual(DiscordPostPlan.Nonce(e.Id, 'p', 0), p);
        Assert.AreNotEqual(a, p);
        Assert.IsLessThanOrEqualTo(25, a.Length);
        Assert.IsLessThanOrEqualTo(25, p.Length);
    }

    [TestMethod]
    public void TheNonce_IsTheSameForTheSameEventPartAndGeneration_AndDiffersOtherwise()
    {
        var id = Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
        var other = Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f1");

        Assert.AreEqual(DiscordPostPlan.Nonce(id, 'a', 0), DiscordPostPlan.Nonce(id, 'a', 0));
        Assert.AreEqual(24, DiscordPostPlan.Nonce(id, 'a', 0).Length);
        Assert.AreNotEqual(DiscordPostPlan.Nonce(id, 'a', 0), DiscordPostPlan.Nonce(other, 'a', 0));
        Assert.AreNotEqual(DiscordPostPlan.Nonce(id, 'a', 0), DiscordPostPlan.Nonce(id, 'p', 0));
        Assert.AreNotEqual(DiscordPostPlan.Nonce(id, 'a', 0), DiscordPostPlan.Nonce(id, 'a', 1));
        Assert.IsTrue(DiscordPostPlan.Nonce(id, 'p', 3).All(char.IsAsciiLetterOrDigit));
    }

    [TestMethod]
    public void AnAnswerOf55Characters_IsSentAsIs_And56IsCutTo55WithAnEllipsis_AndReported()
    {
        // "G: " is 3 characters, so an Activity of 52 makes exactly 55.
        var fits = new string('a', 52);
        var over = new string('b', 53);
        var notes = new List<string>();

        var answers = DiscordPostPlan.Answers([Pick("G", fits), Pick("G", over)], notes);

        Assert.AreEqual("G: " + fits, answers[0].Text);
        Assert.AreEqual(55, answers[0].Text.Length);
        Assert.AreEqual("G: " + new string('b', 51) + "…", answers[1].Text);
        Assert.AreEqual(55, answers[1].Text.Length);
        Assert.AreEqual($"Answer 2 was shortened to Discord's 55 characters: \"{answers[1].Text}\".", Assert.ContainsSingle(notes));
    }

    [TestMethod]
    public async Task AShortenedAnswer_IsReportedInThePostsAnswer()
    {
        var e = await h.SeedEventAsync(72, ("Kart", new string('x', 60)), ("Brawl", "Stock Battle"));

        var post = PostResults.Body(await h.PostAsync(e.Id));

        Assert.AreEqual($"Answer 1 was shortened to Discord's 55 characters: \"Kart: {new string('x', 48)}…\".", Assert.ContainsSingle(post.Notes));
    }

    [TestMethod]
    public void AQuestionOf300Characters_IsSentAsIs_And301IsCutTo300WithAnEllipsis()
    {
        // The question is "Vote: what do we play at " (25) + name + "?" (1).
        var fits = Plan(new string('n', 274));
        var over = Plan(new string('n', 275));

        Assert.AreEqual(300, fits.Poll!.Question.Length);
        Assert.IsTrue(fits.Poll.Question.EndsWith("n?"), fits.Poll.Question);
        Assert.IsEmpty(fits.Notes);
        Assert.AreEqual(300, over.Poll!.Question.Length);
        Assert.AreEqual("Vote: what do we play at " + new string('n', 274) + "…", over.Poll.Question);
        Assert.AreEqual("The poll question was shortened to Discord's 300 characters.", Assert.ContainsSingle(over.Notes));
    }

    // A guard at the builder: an Event holds at most EventEntity.MaximumSelections (5) Selections, so no stored Event
    // reaches Discord's 10.
    [TestMethod]
    public void MoreThanTenSelections_GiveTenAnswers_AndSaySo()
    {
        var notes = new List<string>();

        var answers = DiscordPostPlan.Answers(Enumerable.Range(1, 12).Select(i => Pick($"G{i}", $"A{i}")).ToList(), notes);

        Assert.HasCount(10, answers);
        Assert.AreEqual("G10: A10", answers[^1].Text);
        Assert.AreEqual("Discord allows 10 answers: the last 2 Selections are not in the poll.", Assert.ContainsSingle(notes));
    }

    [TestMethod]
    public void AnAnnouncementOver2000Characters_LosesWholeLinesFromTheEnd_AndEndsWithAnEllipsisLine()
    {
        var notes = new List<string>();
        var lines = new[] { "**Night**", "<t:1:F>" }.Concat(Enumerable.Range(0, 30).Select(i => $"- {new string((char)('a' + i % 26), 98)}")).ToList();
        var text = string.Join("\n", lines);

        var fitted = DiscordPostPlan.FitAnnouncement(text, notes);

        Assert.IsLessThanOrEqualTo(2000, fitted.Length);
        Assert.IsTrue(fitted.EndsWith("\n…"), fitted[^10..]);
        Assert.IsTrue(text.StartsWith(fitted[..^2]), "whole lines kept from the start");
        StringAssert.StartsWith(Assert.ContainsSingle(notes), "The announcement was longer than Discord's 2000 characters");
        var exactly = new string('x', 2000);
        Assert.AreEqual(exactly, DiscordPostPlan.FitAnnouncement(exactly, notes), "2000 characters is sent as is");
        Assert.HasCount(1, notes, "and adds no note");
    }

    private static DiscordPostPlan Plan(string name) =>
        DiscordPostPlan.For(new EventEntity { Name = name, Date = PostHarness.Now.AddHours(72), Selections = [Pick("A", "a"), Pick("B", "b")] }, PostHarness.Now);

    private static Selection Pick(string game, string activity)
    {
        var gameId = Guid.NewGuid();
        return new Selection { Game = new Game { Id = gameId, Name = game }, Activity = new Activity { GameId = gameId, Name = activity } };
    }
}
