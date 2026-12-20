using Azure;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// A close is safe to repeat (#306): a closed row makes no Discord call; a failure at each write (the pick's save, the
/// Event's Winner, the result post, the final save) followed by a repeat ends with one Winner, the one first drawn,
/// and one result message; a Winner chosen by hand is never overwritten. The tie is seeded so a second draw differs:
/// seed 2 draws the second tied answer, seed 1 the first.
/// </summary>
[TestClass]
public sealed class DiscordVoteRepeatTests
{
    private readonly VoteHarness h = new(seed: 2);

    private static readonly (int, int)[] Tie = [(9, 1), (3, 2), (7, 2)];

    [TestMethod]
    public async Task ASecondClose_OfAClosedVote_Is409WithTheStoredResult_AndMakesNoDiscordCall()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 3), (3, 1)]);
        Assert.AreEqual(200, PostResults.Status(await h.CloseAsync(e.Id)));
        var calls = h.Discord.Requests.Count;

        var again = await h.CloseAsync(e.Id);

        Assert.AreEqual(409, PostResults.Status(again));
        var body = PostResults.Body(again);
        Assert.AreEqual((PostHarness.Now, e.Selections[0].Activity.Id, "Kart: Grand Prix", 3), (body.ClosedAt, body.WinnerActivityId, body.WinnerName, body.WinnerVotes));
        Assert.AreEqual(h.Row(e.Id).ResultMessageId, body.ResultMessageId);
        Assert.AreEqual("The vote was already closed on 2027-03-01 12:00 UTC.", body.Message);
        Assert.AreEqual(calls, h.Discord.Requests.Count, "no Discord call");
        Assert.AreEqual(1, h.ResultPosts());
    }

    [TestMethod]
    public async Task ANoVotesClose_IsNotRetried()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([]);
        await h.CloseAsync(e.Id);
        var calls = h.Discord.Requests.Count;

        var again = await h.CloseAsync(e.Id);

        Assert.AreEqual(409, PostResults.Status(again));
        Assert.AreEqual(DiscordVoteText.NobodyVoted, PostResults.Body(again).ResultNote);
        Assert.AreEqual(calls, h.Discord.Requests.Count);
    }

    [TestMethod]
    [DataRow("pick", DisplayName = "the save of the pick")]
    [DataRow("winner", DisplayName = "the Event's Winner write")]
    [DataRow("post", DisplayName = "the result post")]
    [DataRow("close", DisplayName = "the save of the message id")]
    public async Task AFailureAtEachWrite_ThenARepeat_EndsWithTheFirstDrawnWinner_AndOneResultMessage(string failAt)
    {
        var e = await h.SeedPolledAsync();
        h.PollShows(Tie);
        var updates = 0;
        h.Post.BeforePostWrite = kind =>
        {
            if (kind != "update") return;
            updates++;
            if ((failAt == "pick" && updates == 1) || (failAt == "close" && updates == 2))
                throw new RequestFailedException(503, "The server is busy.", "ServerBusy", null);
        };
        if (failAt == "winner") h.Post.BeforeEventUpdate = () => throw new RequestFailedException(503, "The server is busy.", "ServerBusy", null);
        if (failAt == "post")
            h.Discord.Reset(PostHarness.PollMessages).Answer(PostHarness.PollMessages, System.Net.HttpStatusCode.InternalServerError);

        var first = await h.CloseAsync(e.Id);
        Assert.AreNotEqual(200, PostResults.Status(first), $"the {failAt} failure stops the first close");

        // The repeat: storage and Discord work again; a fresh service whose seed would draw the OTHER tied answer.
        h.Post.BeforePostWrite = null;
        h.Post.BeforeEventUpdate = null;
        if (failAt == "post") h.ResultPostsWork();
        h.UseSeed(1);
        var expected = failAt == "pick" ? e.Selections[0].Activity.Id : e.Selections[1].Activity.Id;

        var repeat = await h.CloseAsync(e.Id);

        Assert.AreEqual(200, PostResults.Status(repeat), PostResults.Body(repeat).Message);
        Assert.AreEqual(expected, h.Event(e.Id).WinnerActivityId, failAt == "pick" ? "nothing was stored, so the repeat draws" : "the first draw stands");
        Assert.HasCount(1, h.ResultMessages, "one result message in all");
        var row = h.Row(e.Id);
        Assert.AreEqual(Assert.ContainsSingle(h.ResultMessages).Key, row.ResultMessageId);
        Assert.IsNotNull(row.ClosedAt);
        Assert.AreEqual(expected, row.PickedActivityId);
        CollectionAssert.AreEqual(Enumerable.Repeat(DiscordPostPlan.Nonce(e.Id, 'r', 0), h.ResultPosts()).ToArray(),
            h.Post.Sent(PostHarness.PollMessages).Select(b => b.GetProperty("nonce").GetString()).ToArray(), "every try sends the same nonce");
        Assert.DoesNotContain("The server is busy", h.Logged(), "no exception text is logged");
    }

    [TestMethod]
    public async Task AResultPostedButNotStored_IsFoundAgainByItsNonce_NotPostedTwice()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 2)]);
        var updates = 0;
        h.Post.BeforePostWrite = kind =>
        {
            if (kind == "update" && ++updates == 2) throw new RequestFailedException(503, "The server is busy.", "ServerBusy", null);
        };

        var first = await h.CloseAsync(e.Id);

        Assert.AreEqual(502, PostResults.Status(first));
        Assert.AreEqual(DiscordVoteService.Interrupted, PostResults.Body(first).Message);
        var posted = Assert.ContainsSingle(h.ResultMessages).Key;
        StringAssert.Contains(h.Logged(), posted, "the Warning names the message Discord created");

        h.Post.BeforePostWrite = null;
        Assert.AreEqual(200, PostResults.Status(await h.CloseAsync(e.Id)));
        Assert.AreEqual(2, h.ResultPosts(), "the repeat resends with the same nonce");
        Assert.AreEqual((posted, 1), (h.Row(e.Id).ResultMessageId, h.ResultMessages.Count), "and Discord returns the first message");
    }

    [TestMethod]
    public async Task AWinnerChosenByHandBeforeTheClose_Is422_AndNothingIsReadOrSent()
    {
        var e = await h.SeedPolledAsync();
        var stored = h.Event(e.Id);
        stored.WinnerActivityId = e.Selections[2].Activity.Id;
        await h.Post.Events.UpsertAsync(stored);
        h.PollShows([(7, 5)]);

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(422, PostResults.Status(result));
        Assert.AreEqual(DiscordVoteService.WinnerAlready, PostResults.Body(result).Message);
        Assert.AreEqual(e.Selections[2].Activity.Id, h.Event(e.Id).WinnerActivityId);
        Assert.IsEmpty(h.Discord.Requests);
        Assert.IsNull(h.Row(e.Id).ClosedAt);
    }

    [TestMethod]
    public async Task AWinnerChosenByHandWhileTheVoteCloses_StaysAsChosen_ClosesTheRow_AndPostsNothing()
    {
        var e = await h.SeedPolledAsync();
        h.PollShows([(7, 5)]);
        var byHand = e.Selections[2].Activity.Id;
        // Between the close's read of the Event and its Winner write, an admin saves the Event with a Winner.
        h.Post.BeforeEventUpdate = () =>
        {
            h.Post.BeforeEventUpdate = null;
            var edited = h.Event(e.Id);
            edited.WinnerActivityId = byHand;
            h.Post.Events.UpsertAsync(edited).GetAwaiter().GetResult();
        };

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(409, PostResults.Status(result));
        Assert.AreEqual(byHand, h.Event(e.Id).WinnerActivityId, "the Winner chosen by hand is not overwritten");
        var body = PostResults.Body(result);
        Assert.AreEqual("The vote is closed. " + DiscordVoteService.DecidedByHand, body.Message);
        Assert.AreEqual((PostHarness.Now, DiscordVoteService.DecidedByHand, (Guid?)null), (h.Row(e.Id).ClosedAt, h.Row(e.Id).ResultNote, h.Row(e.Id).PickedActivityId));
        Assert.AreEqual(0, h.ResultPosts(), "no message for a winner that was not set");
    }

    [TestMethod]
    public async Task AnEventChangedWhileTheVoteCloses_IsNotOverwritten_AndTheNextCloseSetsTheFirstPick()
    {
        h.UseSeed(2);
        var e = await h.SeedPolledAsync();
        h.PollShows(Tie);
        h.Post.BeforeEventUpdate = () =>
        {
            h.Post.BeforeEventUpdate = null;
            var edited = h.Event(e.Id);
            edited.Name = "Renamed night";
            h.Post.Events.UpsertAsync(edited).GetAwaiter().GetResult();
        };

        var result = await h.CloseAsync(e.Id);

        Assert.AreEqual(409, PostResults.Status(result));
        Assert.AreEqual(DiscordVoteService.ChangedMeanwhile, PostResults.Body(result).Message);
        Assert.AreEqual(("Renamed night", (Guid?)null), (h.Event(e.Id).Name, h.Event(e.Id).WinnerActivityId), "the edit stays and no Winner is written over it");
        Assert.AreEqual(0, h.ResultPosts());

        h.UseSeed(1);
        Assert.AreEqual(200, PostResults.Status(await h.CloseAsync(e.Id)));
        Assert.AreEqual((e.Selections[1].Activity.Id, "Renamed night"), (h.Event(e.Id).WinnerActivityId, h.Event(e.Id).Name));
        StringAssert.StartsWith(Assert.ContainsSingle(h.ResultTexts()), "The vote for Renamed night is closed: Brawl: Stock Battle wins");
    }
}
