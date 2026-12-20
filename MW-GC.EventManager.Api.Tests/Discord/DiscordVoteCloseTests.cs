using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// Closing the vote (#306): the three outcomes (a clear winner, a tie drawn at random, no votes), a count Discord has
/// not finished, a poll still running, and counting by Discord's answer ids through the stored map. The seeded answers
/// are Discord's ids 7, 3 and 9 in slot order (Kart: Grand Prix, Brawl: Stock Battle, Puzzle: Tiles).
/// </summary>
[TestClass]
public sealed class DiscordVoteCloseTests
{
    private VoteHarness h = new();

    [TestCleanup]
    public void NoVoterIsEverRead() => Assert.AreEqual(0, h.VoterReads(), "closing a vote reads counts only, never who voted");

    private static Guid Slot(Shared.Entities.EventEntity e, int index) => e.Selections[index].Activity.Id;

    [TestMethod]
    public async Task AClearWinner_IsTheEventsWinner_PostedOnce_AndTheRowIsClosedWithTheMessageId()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(3, 1), (7, 3)]);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.Closed, outcome.Result, outcome.Message);
        Assert.AreEqual(Slot(e, 0), h.Event(e.Id).WinnerActivityId);
        Assert.AreEqual(1, h.ResultPosts(), "exactly one message post");
        Assert.AreEqual("The vote for Game night is closed: Kart: Grand Prix wins (3 votes).", Assert.ContainsSingle(h.ResultTexts()));
        var row = h.Row(e.Id);
        Assert.AreEqual(PostHarness.Now, row.ClosedAt);
        Assert.AreEqual(Assert.ContainsSingle(h.ResultMessages).Key, row.ResultMessageId);
        Assert.AreEqual((Slot(e, 0), 3, "Kart: Grand Prix", ""), (row.PickedActivityId, row.PickedVotes, row.PickedName, row.ResultNote));
        Assert.AreEqual(0, h.Discord.Count(VoteHarness.ExpirePath()), "a poll that has ended is not ended again");
        Assert.AreEqual("The vote is closed: Kart: Grand Prix wins (3 votes).", outcome.Message);
    }

    [TestMethod]
    public async Task TheResultMessage_HasItsOwnNonce_EnforcedWithNoMentions_InThePollChannel()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 1)]);

        await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        var sent = Assert.ContainsSingle(h.Post.Sent(PostHarness.PollMessages));
        Assert.AreEqual(DiscordPostPlan.Nonce(e.Id, 'r', 0), sent.GetProperty("nonce").GetString());
        Assert.IsTrue(sent.GetProperty("enforce_nonce").GetBoolean());
        Assert.AreEqual(0, sent.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        Assert.IsFalse(sent.TryGetProperty("poll", out _));
        Assert.AreEqual("The vote for Game night is closed: Kart: Grand Prix wins (1 vote).", sent.GetProperty("content").GetString());
        Assert.AreNotEqual(DiscordPostPlan.Nonce(e.Id, 'a', 0), DiscordPostPlan.Nonce(e.Id, 'r', 0));
        Assert.AreNotEqual(DiscordPostPlan.Nonce(e.Id, 'p', 0), DiscordPostPlan.Nonce(e.Id, 'r', 0));
    }

    [TestMethod]
    [DataRow(1, 0, DisplayName = "seed 1 draws the first tied answer")]
    [DataRow(2, 1, DisplayName = "seed 2 draws the second tied answer")]
    public async Task ATie_IsDrawnAtRandom_AmongTheTiedAnswersOnly_AndTheNoteSaysSo(int seed, int drawn)
    {
        h = new VoteHarness(seed);
        var e = await h.SeedPolledAsync();
        h.PollShows([(9, 1), (3, 2), (7, 2)]);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.Closed, outcome.Result, outcome.Message);
        Assert.AreEqual(Slot(e, drawn), h.Event(e.Id).WinnerActivityId);
        const string tie = "It was a tie between 2 answers with 2 votes each, so the winner was drawn at random.";
        Assert.AreEqual(tie, h.Row(e.Id).ResultNote);
        var name = drawn == 0 ? "Kart: Grand Prix" : "Brawl: Stock Battle";
        Assert.AreEqual($"The vote for Game night is closed: {name} wins (2 votes). {tie}", Assert.ContainsSingle(h.ResultTexts()));
    }

    [TestMethod]
    public async Task ATie_NeverPicksAnAnswerThatIsNotTied_WhateverTheSeed()
    {
        for (var seed = 0; seed < 40; seed++)
        {
            h = new VoteHarness(seed);
            var e = await h.SeedPolledAsync();
            h.PollShows([(9, 1), (3, 2), (7, 2)]);

            await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

            CollectionAssert.Contains(new[] { Slot(e, 0), Slot(e, 1) }, h.Event(e.Id).WinnerActivityId, $"seed {seed}");
        }
    }

    [TestMethod]
    public async Task NoVotes_PicksNobody_KeepsTheEvent_ClosesTheRowWithTheNote_AndPostsNothing()
    {
        var e = await h.SeedPolledAsync();
        var before = h.Event(e.Id).ETag;
        h.PollShows([]);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.Closed, outcome.Result, outcome.Message);
        Assert.AreEqual("The vote is closed. " + DiscordVoteText.NobodyVoted, outcome.Message);
        var stored = h.Event(e.Id);
        Assert.IsNull(stored.WinnerActivityId);
        Assert.AreEqual(before, stored.ETag, "the Event is not written: it keeps its Selections");
        Assert.HasCount(3, stored.Selections);
        var row = h.Row(e.Id);
        Assert.AreEqual((PostHarness.Now, DiscordVoteText.NobodyVoted, "", (Guid?)null), (row.ClosedAt, row.ResultNote, row.ResultMessageId, row.PickedActivityId));
        Assert.AreEqual(0, h.ResultPosts());
    }

    [TestMethod]
    public async Task VotesOnlyForAnswersNotInTheMap_CountAsNoVotes()
    {
        var e = await h.SeedPolledAsync();
        // Ids 1, 2 and 4 are no answer of this poll (its answers are 7, 3 and 9).
        h.PollShows([(1, 5), (2, 4), (4, 1)]);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual("The vote is closed. " + DiscordVoteText.NobodyVoted, outcome.Message);
        Assert.IsNull(h.Event(e.Id).WinnerActivityId);
    }

    [TestMethod]
    public async Task VotesAreCountedByAnswerId_ThroughTheStoredMap_NotByPositionOrSlotOrder()
    {
        var e = await h.SeedPolledAsync();
        // By id: 7 (slot 0) has 5. By position in answer_counts: slot 2 would get 5. As ids 1..3: nobody voted.
        h.PollShows([(9, 1), (3, 2), (7, 5)]);

        await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(Slot(e, 0), h.Event(e.Id).WinnerActivityId);
        Assert.AreEqual(5, h.Row(e.Id).PickedVotes);
    }

    [TestMethod]
    public async Task NotFinalized_PicksAndPostsNothing_ChangesNoRow_AndALaterCloseOnceFinalizedPicks()
    {
        var e = await h.SeedPolledAsync();
        var rowTag = h.Row(e.Id).ETag;
        var eventTag = h.Event(e.Id).ETag;
        h.PollShows([(7, 3)], finalized: false);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.TryAgain, outcome.Result);
        Assert.AreEqual(DiscordVoteText.StillCounting, outcome.Message);
        Assert.AreEqual((rowTag, eventTag), (h.Row(e.Id).ETag, h.Event(e.Id).ETag), "no row changed");
        Assert.AreEqual(0, h.ResultPosts());

        h.PollShows([(7, 3)], finalized: true);
        Assert.AreEqual(DiscordCloseResult.Closed, (await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None)).Result);
        Assert.AreEqual(Slot(e, 0), h.Event(e.Id).WinnerActivityId);
    }

    [TestMethod]
    public async Task APollStillRunning_IsLeftAloneByTheTimer_WithOnlyTheRead()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 3)], endedMinutesAgo: -10);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: false, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.NotEnded, outcome.Result);
        Assert.AreEqual(1, h.Discord.Count(VoteHarness.MessagePath()));
        Assert.AreEqual(1, h.Discord.Requests.Count, "no call beyond the read");
        Assert.IsNull(h.Row(e.Id).ClosedAt);
    }

    [TestMethod]
    public async Task APollStillRunning_IsEndedByTheButton_OnceThroughExpire_ThenItsResultsAreRead()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(3, 4), (7, 1)], endedMinutesAgo: -600);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.Closed, outcome.Result, outcome.Message);
        Assert.AreEqual(1, h.Discord.Count(VoteHarness.ExpirePath()));
        CollectionAssert.AreEqual(new[] { "GET " + VoteHarness.MessagePath(), "POST " + VoteHarness.ExpirePath(), "POST " + PostHarness.PollMessages },
            h.Discord.Requests.Select(r => $"{r.Method} {r.Uri.AbsolutePath["/api/v10/".Length..]}").ToArray());
        Assert.AreEqual(Slot(e, 1), h.Event(e.Id).WinnerActivityId);
    }

    [TestMethod]
    public async Task APollEndedEarly_ThatDiscordIsStillCounting_SaysSo_AndPicksNothing()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(3, 4)], finalized: false, endedMinutesAgo: -600);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual((DiscordCloseResult.TryAgain, DiscordVoteText.StillCounting), (outcome.Result, outcome.Message));
        Assert.AreEqual(1, h.Discord.Count(VoteHarness.ExpirePath()));
        Assert.IsNull(h.Event(e.Id).WinnerActivityId);
        Assert.IsNull(h.Row(e.Id).PickedActivityId);
    }

    [TestMethod]
    public async Task ANameWithMarkdownOrAMention_IsMadeSafeInTheResultMessage()
    {
        var e = await h.SeedPolledAsync();
        var stored = h.Event(e.Id);
        stored.Name = "**Big** @everyone night";
        await h.Post.Events.UpsertAsync(stored);
        h.PollShows([(7, 2)]);

        await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual("The vote for \\*\\*Big\\*\\* @\u200Beveryone night is closed: Kart: Grand Prix wins (2 votes).", Assert.ContainsSingle(h.ResultTexts()));
    }

    [TestMethod]
    public async Task AWinningAnswerNoLongerAmongTheSelections_PicksNobody_AndSaysSo()
    {
        var e = await h.SeedPolledAsync();
        var stored = h.Event(e.Id);
        stored.Selections.RemoveAt(0);
        await h.Post.Events.UpsertAsync(stored);
        h.PollShows([(7, 4), (3, 1)]);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.Closed, outcome.Result);
        Assert.AreEqual("The vote is closed. " + DiscordVoteService.WinnerGone, outcome.Message);
        Assert.IsNull(h.Event(e.Id).WinnerActivityId);
        Assert.AreEqual((DiscordVoteService.WinnerGone, PostHarness.Now), (h.Row(e.Id).ResultNote, h.Row(e.Id).ClosedAt));
        Assert.AreEqual(0, h.ResultPosts());
    }

    [TestMethod]
    public async Task NoLogLineOrMessage_CarriesTheToken()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 2)]);
        h.Discord.Reset(PostHarness.PollMessages).Answer(PostHarness.PollMessages, System.Net.HttpStatusCode.Unauthorized);

        var outcome = await h.Service.CloseAsync(e.Id, endEarly: true, CancellationToken.None);

        Assert.AreEqual(DiscordCloseResult.Failed, outcome.Result);
        Assert.DoesNotContain(Token, h.Logged());
        Assert.DoesNotContain(Token, outcome.Message);
    }
}
