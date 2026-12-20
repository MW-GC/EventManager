using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using Bunit;
using MW_GC.EventManager.Shared.Models;
using MW_GC.EventManager.Web.Shared.Events;
using static MW_GC.EventManager.Web.Tests.PageActions;

namespace MW_GC.EventManager.Web.Tests;

// #306: Close the vote and pick the winner, in the Event's Discord post panel, over a stub API. The API's answers are
// written as it sends them (a DiscordPost with the stored result and a message).
[TestClass]
public sealed class EventDiscordVoteTests : IDisposable
{
    private const string CloseText = "Close the vote and pick the winner";
    private static readonly Guid EventId = Guid.Parse("1a2b3c4d-5e6f-4a8b-9c0d-1e2f3a4b5c6d");
    private static readonly Guid Kart = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    private static readonly string PostPath = $"/api/events/{EventId}/discord-post";
    private static readonly string ClosePath = PostPath + "/close";
    private static readonly DateTimeOffset PostedAt = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly StubApiHandler api = new();
    private readonly PageHarness harness;

    public EventDiscordVoteTests() => harness = new PageHarness(api);

    public void Dispose() => harness.Dispose();

    private static DiscordPost Posted(bool poll = true, DateTimeOffset? closedAt = null, string winner = "", int votes = 0, string note = "",
        string message = "Posted to Discord on 2027-03-01 12:00 UTC.") => new()
    {
        EventId = EventId, AnnouncementChannelId = "222222222222222222", AnnouncementMessageId = "900000000000000001",
        PollChannelId = poll ? "333333333333333333" : "", PollMessageId = poll ? "900000000000000002" : "", PostedAt = PostedAt,
        NoPollReason = poll ? "" : "The Event has fewer than 2 Selections, so there is nothing to vote on: only the announcement is posted.",
        ClosedAt = closedAt, WinnerActivityId = winner.Length > 0 ? Kart : null, WinnerName = winner, WinnerVotes = votes, ResultNote = note,
        ResultMessageId = winner.Length > 0 ? "900000000000000801" : "", Message = message,
    };

    private static HttpResponseMessage Answer(HttpStatusCode status, DiscordPost body) => new(status) { Content = JsonContent.Create(body) };

    private IRenderedComponent<EventDiscordPost> Render()
    {
        var cut = harness.Render<EventDiscordPost>(p => p.Add(c => c.EventId, EventId));
        cut.WaitForAssertion(() => Assert.IsFalse(cut.FindAll("fluent-button").First().IsBusy(), "the read finished"));
        return cut;
    }

    private static IElement? CloseButton(IRenderedComponent<EventDiscordPost> cut) =>
        cut.FindAll("fluent-button").SingleOrDefault(b => b.TextContent.Trim() == CloseText);

    private static string? Result(IRenderedComponent<EventDiscordPost> cut) => cut.FindAll(".discord-vote-result").SingleOrDefault()?.TextContent.Trim();

    private static string? Error(IRenderedComponent<EventDiscordPost> cut) => cut.FindAll("[role=alert]").SingleOrDefault()?.TextContent.Trim();

    [TestMethod]
    public void APostedOpenPoll_OffersCloseTheVote_AndShowsNoResult()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());

        var cut = Render();

        Assert.IsNotNull(CloseButton(cut));
        Assert.IsNull(Result(cut));
    }

    [TestMethod]
    public void NoCloseButton_WhenNothingIsPosted_OrThereIsNoPoll_OrTheVoteIsClosed()
    {
        Assert.IsNull(CloseButton(Render()), "nothing posted");

        api.Json(HttpMethod.Get, PostPath, Posted(poll: false));
        Assert.IsNull(CloseButton(Render()), "announcement only");

        api.Json(HttpMethod.Get, PostPath, new DiscordPost
        {
            EventId = EventId, PollChannelId = "333333333333333333", PollMessageId = "900000000000000002", AnnouncementMessageId = "900000000000000001",
        });
        Assert.IsNull(CloseButton(Render()), "a post not finished yet");

        api.Json(HttpMethod.Get, PostPath, Posted(closedAt: PostedAt.AddDays(2), winner: "Kart: Grand Prix", votes: 3));
        Assert.IsNull(CloseButton(Render()), "closed");
    }

    [TestMethod]
    public void AClosedVote_ShowsItsResultLine()
    {
        api.Json(HttpMethod.Get, PostPath, Posted(closedAt: PostedAt.AddDays(2), winner: "Kart: Grand Prix", votes: 3));

        Assert.AreEqual("The vote is closed: Kart: Grand Prix wins (3 votes).", Result(Render()));
    }

    [TestMethod]
    public void AClosedVoteWithATie_ShowsTheTieNote()
    {
        const string tie = "It was a tie between 2 answers with 2 votes each, so the winner was drawn at random.";
        api.Json(HttpMethod.Get, PostPath, Posted(closedAt: PostedAt.AddDays(2), winner: "Brawl: Stock Battle", votes: 2, note: tie));

        Assert.AreEqual($"The vote is closed: Brawl: Stock Battle wins (2 votes). {tie}", Result(Render()));
    }

    [TestMethod]
    public async Task Pressing_ClosesOnce_AndShowsTheResult_AndTheButtonGoes()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.OK,
            Posted(closedAt: PostedAt.AddDays(2), winner: "Kart: Grand Prix", votes: 1, message: "The vote is closed: Kart: Grand Prix wins (1 vote).")));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual("The vote is closed: Kart: Grand Prix wins (1 vote).", Result(cut)));
        Assert.AreEqual(1, api.Count(HttpMethod.Post, ClosePath));
        Assert.AreEqual(0, api.Count(HttpMethod.Post, PostPath), "closing posts nothing anew");
        Assert.IsNull(CloseButton(cut));
        Assert.IsNull(Error(cut));
    }

    [TestMethod]
    public async Task NobodyVoted_ShowsTheNoVotesNote()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.OK, Posted(closedAt: PostedAt.AddDays(2), note: "Nobody voted. Pick the winner by hand.")));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual("The vote is closed. Nobody voted. Pick the winner by hand.", Result(cut)));
    }

    [TestMethod]
    public async Task ADoubleClick_SendsOneClose()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        var gate = api.Hold(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.OK, Posted(closedAt: PostedAt, winner: "Kart: Grand Prix", votes: 1)));
        var cut = Render();
        var press = ClickHandler(cut, CloseText);

        var first = cut.InvokeAsync(() => press.InvokeAsync(new()));
        await cut.InvokeAsync(() => press.InvokeAsync(new()));
        Assert.IsTrue(CloseButton(cut)!.IsBusy(), "the button shows its spinner while the close runs");
        gate.SetResult();
        await first;

        cut.WaitForAssertion(() => Assert.IsNotNull(Result(cut)));
        Assert.AreEqual(1, api.Count(HttpMethod.Post, ClosePath));
    }

    [TestMethod]
    public async Task A502_ShowsItsMessage_KeepsWhatIsPosted_AndStillOffersTheButton()
    {
        const string message = "The vote could not be read from Discord. Discord had a problem (HTTP 500). Try again shortly. Nothing was picked.";
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.BadGateway, Posted(message: message)));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual(message, Error(cut)));
        Assert.IsNotNull(CloseButton(cut));
        Assert.AreEqual("Post again (replace)", cut.FindAll("fluent-button").First().TextContent.Trim());
    }

    [TestMethod]
    public async Task A502WithoutThePost_KeepsThePanelAsItWas()
    {
        const string message = "The result is posted, but it could not be stored. Close the vote again to finish.";
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.BadGateway, new DiscordPost { EventId = EventId, Message = message }));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual(message, Error(cut)));
        Assert.IsNotNull(CloseButton(cut), "the stored post is kept, so the button is still offered");
        Assert.AreEqual("Post again (replace)", cut.FindAll("fluent-button").First().TextContent.Trim());
    }

    [TestMethod]
    public async Task StillCounting_ShowsTheMessage_AndKeepsTheButton()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.Conflict, Posted(message: "Discord is still counting. Try again in a minute.")));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual("Discord is still counting. Try again in a minute.", Error(cut)));
        Assert.IsNotNull(CloseButton(cut));
        Assert.IsNull(Result(cut));
    }

    // The API's "another close is running" answer carries only the message, no stored post: the panel stays as it was.
    [TestMethod]
    public async Task ABusy409WithoutThePost_KeepsThePanelAsItWas_AndShowsTheMessage()
    {
        const string busy = "Another close of this vote is running. Try again in a minute.";
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.Conflict, new DiscordPost { EventId = EventId, Message = busy }));
        var cut = Render();
        var status = cut.Find(".discord-post-status").TextContent.Trim();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual(busy, Error(cut)));
        Assert.AreEqual(status, cut.FindAll(".discord-post-status").SingleOrDefault()?.TextContent.Trim(), "the status line stays");
        Assert.AreEqual("Post again (replace)", cut.FindAll("fluent-button").First().TextContent.Trim());
        Assert.IsNotNull(CloseButton(cut), "the close button is still offered");
        Assert.IsNull(Result(cut));
    }

    [TestMethod]
    public async Task A409WithAClosedStoredPost_ReplacesThePanelsPost()
    {
        const string message = "The vote was already closed on 2027-03-02 12:00 UTC.";
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.Conflict,
            Posted(closedAt: PostedAt.AddDays(1), winner: "Brawl: Stock Battle", votes: 4, message: message)));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual("The vote is closed: Brawl: Stock Battle wins (4 votes).", Result(cut)));
        Assert.AreEqual(message, Error(cut));
        Assert.IsNull(CloseButton(cut), "the closed post replaced the open one");
    }

    [TestMethod]
    public async Task AlreadyClosed_ShowsTheStoredResult_AndTheMessage()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, ClosePath, () => Answer(HttpStatusCode.Conflict,
            Posted(closedAt: PostedAt, winner: "Kart: Grand Prix", votes: 2, message: "The vote was already closed on 2027-03-01 12:00 UTC.")));
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual("The vote is closed: Kart: Grand Prix wins (2 votes).", Result(cut)));
        Assert.AreEqual("The vote was already closed on 2027-03-01 12:00 UTC.", Error(cut));
        Assert.IsNull(CloseButton(cut));
    }

    [TestMethod]
    public async Task TheApiOffline_SaysSo()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.Offline(HttpMethod.Post, ClosePath);
        var cut = Render();

        await CloseButton(cut)!.ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual("Could not reach the server. Check the connection and try again.", Error(cut)));
    }

    // The client's route exists on the API, as the route contract checks for the other services.
    [TestMethod]
    public void TheCloseRoute_IsDeclaredByTheApi()
    {
        var route = typeof(API.Functions.DiscordVoteFunctions).GetMethods()
            .SelectMany(m => m.GetParameters())
            .Select(p => p.GetCustomAttributes(typeof(Microsoft.Azure.Functions.Worker.HttpTriggerAttribute), false).OfType<Microsoft.Azure.Functions.Worker.HttpTriggerAttribute>().SingleOrDefault())
            .OfType<Microsoft.Azure.Functions.Worker.HttpTriggerAttribute>()
            .Select(t => $"{t.Methods![0].ToUpperInvariant()} api/{t.Route}")
            .Single();

        Assert.AreEqual("POST api/events/{id:guid}/discord-post/close", route);
    }
}
