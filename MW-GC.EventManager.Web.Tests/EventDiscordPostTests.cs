using System.Net;
using System.Net.Http.Json;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;
using MW_GC.EventManager.Web.Pages;
using MW_GC.EventManager.Web.Services;
using MW_GC.EventManager.Web.Shared.Events;
using static MW_GC.EventManager.Web.Tests.PageActions;

namespace MW_GC.EventManager.Web.Tests;

// #305: Post to Discord in the Event details, over a stub API. The API's answers are written as it sends them (a
// DiscordPost with a message); every message the page shows is the API's, word for word, or written out here.
[TestClass]
public sealed class EventDiscordPostTests : IDisposable
{
    private static readonly Guid EventId = Guid.Parse("0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0");
    private static readonly string PostPath = $"/api/events/{EventId}/discord-post";
    private static readonly DateTimeOffset PostedAt = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly StubApiHandler api = new();
    private readonly PageHarness harness;

    public EventDiscordPostTests() => harness = new PageHarness(api);

    public void Dispose() => harness.Dispose();

    private static DiscordPost Posted(string message = "Posted the announcement and the vote.", string noPoll = "", List<string>? notes = null) => new()
    {
        EventId = EventId, AnnouncementChannelId = "222222222222222222", AnnouncementMessageId = "900000000000000001",
        PollChannelId = noPoll.Length > 0 ? "" : "333333333333333333", PollMessageId = noPoll.Length > 0 ? "" : "900000000000000002",
        PostedAt = PostedAt, NoPollReason = noPoll, Notes = notes ?? [], Message = message,
    };

    private static HttpResponseMessage Answer(HttpStatusCode status, DiscordPost body) => new(status) { Content = JsonContent.Create(body) };

    private IRenderedComponent<EventDiscordPost> Render()
    {
        var cut = harness.Render<EventDiscordPost>(p => p.Add(c => c.EventId, EventId));
        cut.WaitForAssertion(() => Assert.IsFalse(Button(cut).IsBusy(), "the read finished"));
        return cut;
    }

    private static IElement Button(IRenderedComponent<EventDiscordPost> cut) =>
        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() is "Post to Discord" or "Post again (replace)");

    private static string? Status(IRenderedComponent<EventDiscordPost> cut) => cut.FindAll("[role=status]").SingleOrDefault()?.TextContent.Trim();

    private static string? Error(IRenderedComponent<EventDiscordPost> cut) => cut.FindAll("[role=alert]").SingleOrDefault()?.TextContent.Trim();

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("f");

    [TestMethod]
    public void NothingPosted_OffersPostToDiscord_AndSaysNothingElse()
    {
        var cut = Render();

        Assert.AreEqual("Post to Discord", Button(cut).TextContent.Trim());
        Assert.IsNull(Status(cut));
        Assert.IsNull(Error(cut));
        Assert.AreEqual(1, api.Count(HttpMethod.Get, PostPath));
    }

    [TestMethod]
    public void AlreadyPosted_ShowsPostedWithTheDate_AndOffersPostAgain()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());

        var cut = Render();

        Assert.AreEqual($"Posted to Discord {Local(PostedAt)}.", Status(cut));
        Assert.AreEqual("Post again (replace)", Button(cut).TextContent.Trim());
    }

    [TestMethod]
    public async Task Pressing_PostsOnce_ShowsPosted_AndAnyShortenedText()
    {
        api.On(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.OK, Posted(notes: ["Answer 1 was shortened to Discord's 55 characters: \"x…\"."])));
        var cut = Render();

        await Button(cut).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual($"Posted to Discord {Local(PostedAt)}.", Status(cut)));
        Assert.AreEqual(1, api.Count(HttpMethod.Post, PostPath));
        Assert.AreEqual("Answer 1 was shortened to Discord's 55 characters: \"x…\".", cut.Find(".discord-post-note").TextContent.Trim());
        Assert.AreEqual("Post again (replace)", Button(cut).TextContent.Trim());
    }

    [TestMethod]
    public async Task ADoubleClick_SendsOnePost()
    {
        var gate = api.Hold(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.OK, Posted()));
        var cut = Render();
        var press = ClickHandler(cut, "Post to Discord");

        var first = cut.InvokeAsync(() => press.InvokeAsync(new()));
        await cut.InvokeAsync(() => press.InvokeAsync(new()));
        Assert.IsTrue(Button(cut).IsBusy(), "the button shows its spinner while the post runs");
        gate.SetResult();
        await first;

        cut.WaitForAssertion(() => Assert.IsNotNull(Status(cut)));
        Assert.AreEqual(1, api.Count(HttpMethod.Post, PostPath));
    }

    [TestMethod]
    public async Task AnAnnouncementOnlyPost_SaysWhyThereIsNoVote()
    {
        const string reason = "The Event has fewer than 2 Selections, so there is nothing to vote on: only the announcement is posted.";
        api.On(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.OK, Posted(noPoll: reason)));
        var cut = Render();

        await Button(cut).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual($"Posted to Discord {Local(PostedAt)}. {reason}", Status(cut)));
    }

    [TestMethod]
    [DataRow(422, "The Event starts in 10 hours. The vote closes 24 hours before the start and a Discord poll runs at least 1 hour, so the Event must be at least 25 hours away. Nothing was posted.", DisplayName = "too close")]
    [DataRow(422, "No bot token is stored. Save it on the Settings page first. Nothing was posted.", DisplayName = "no token")]
    [DataRow(422, "Save the announcement channel id and the poll channel id on the Settings page first. Nothing was posted.", DisplayName = "no channels")]
    [DataRow(502, "Nothing was posted: the announcement failed. Discord rejected the bot token (401). Paste the current token from the Developer Portal.", DisplayName = "Discord refused")]
    public async Task ARefusedPost_ShowsTheApisMessage_AndStillOffersPostToDiscord(int status, string message)
    {
        api.On(HttpMethod.Post, PostPath, () => Answer((HttpStatusCode)status, new DiscordPost { EventId = EventId, Message = message }));
        var cut = Render();

        await Button(cut).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual(message, Error(cut)));
        Assert.IsNull(Status(cut));
        Assert.AreEqual("Post to Discord", Button(cut).TextContent.Trim());
    }

    [TestMethod]
    public async Task APollThatFailed_ShowsWhatIsStillPosted_AndTheReason()
    {
        const string message = "The announcement is posted, but the poll is not. Discord had a problem (HTTP 500). Try again shortly. Post again to add the poll.";
        var kept = new DiscordPost { EventId = EventId, AnnouncementChannelId = "222222222222222222", AnnouncementMessageId = "900000000000000001", Message = message };
        api.On(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.BadGateway, kept));
        var cut = Render();

        await Button(cut).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual(message, Error(cut)));
        Assert.AreEqual("The announcement is posted, but the vote is not yet.", Status(cut));
        Assert.AreEqual("Post to Discord", Button(cut).TextContent.Trim(), "a retry posts the missing part");
    }

    [TestMethod]
    public async Task A409_ShowsWhatIsPosted_AndOffersPostAgain()
    {
        const string message = "This Event is already posted to Discord (on 2027-03-01 12:00 UTC). Use Post again (replace) to post it anew.";
        api.On(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.Conflict, Posted(message)));
        var cut = Render();

        await Button(cut).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual(message, Error(cut)));
        Assert.AreEqual($"Posted to Discord {Local(PostedAt)}.", Status(cut));
        Assert.AreEqual("Post again (replace)", Button(cut).TextContent.Trim());
    }

    [TestMethod]
    public async Task PostAgain_AsksFirst_AndCancelSendsNothing()
    {
        api.Json(HttpMethod.Get, PostPath, Posted());
        var cut = Render();

        await Button(cut).ClickAsync(new());

        Assert.AreEqual("Replace the Discord post? The bot deletes its announcement and vote (with any votes cast) and posts them anew.",
            cut.Find(".discord-post-question").TextContent.Trim());
        await cut.FindAll("fluent-button").Single(b => b.TextContent.Trim() == "Cancel").ClickAsync(new());

        Assert.AreEqual(0, api.Count(HttpMethod.Post, PostPath));
        Assert.AreEqual("Post again (replace)", Button(cut).TextContent.Trim());
    }

    [TestMethod]
    public async Task PostAgain_ThenReplace_SendsReplaceTrue_AndShowsTheNewPost()
    {
        var later = PostedAt.AddHours(1);
        var queries = new List<string>();
        using var recorded = Recorded(queries);
        api.Json(HttpMethod.Get, PostPath, Posted());
        api.On(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.OK, new DiscordPost
        {
            EventId = EventId, AnnouncementMessageId = "900000000000000003", PollMessageId = "900000000000000004", PostedAt = later,
            Message = "Replaced the Discord post.",
        }));
        var cut = recorded.Render();
        cut.WaitForAssertion(() => Assert.AreEqual("Post again (replace)", Button(cut).TextContent.Trim()));

        await Button(cut).ClickAsync(new());
        await cut.FindAll("fluent-button").Single(b => b.TextContent.Trim() == "Replace").ClickAsync(new());

        cut.WaitForAssertion(() => Assert.AreEqual($"Posted to Discord {Local(later)}.", Status(cut)));
        CollectionAssert.AreEqual(new[] { $"GET {PostPath}", $"POST {PostPath}?replace=true" }, queries);
    }

    [TestMethod]
    public async Task AFirstPost_SendsNoReplaceQuery()
    {
        var queries = new List<string>();
        using var recorded = Recorded(queries);
        api.On(HttpMethod.Post, PostPath, () => Answer(HttpStatusCode.OK, Posted()));
        var cut = recorded.Render();
        cut.WaitForAssertion(() => Assert.IsFalse(Button(cut).IsBusy()));

        await Button(cut).ClickAsync(new());

        cut.WaitForAssertion(() => Assert.IsNotNull(Status(cut)));
        CollectionAssert.AreEqual(new[] { $"GET {PostPath}", $"POST {PostPath}" }, queries);
    }

    // The client's two routes exist on the API, as the route contract checks for the other services.
    [TestMethod]
    public void BothRoutes_AreDeclaredByTheApi()
    {
        var routes = typeof(API.Functions.DiscordPostFunctions).GetMethods()
            .SelectMany(m => m.GetParameters())
            .Select(p => p.GetCustomAttributes(typeof(Microsoft.Azure.Functions.Worker.HttpTriggerAttribute), false).OfType<Microsoft.Azure.Functions.Worker.HttpTriggerAttribute>().SingleOrDefault())
            .OfType<Microsoft.Azure.Functions.Worker.HttpTriggerAttribute>()
            .Select(t => $"{t.Methods![0].ToUpperInvariant()} api/{t.Route}")
            .Order().ToArray();

        CollectionAssert.AreEqual(new[] { "GET api/events/{id:guid}/discord-post", "POST api/events/{id:guid}/discord-post" }, routes);
    }

    // The component alone over the stub, behind a handler that records each request's method and path with its query
    // string (the stub matches routes without it).
    private RecordedContext Recorded(List<string> sent)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddFluentUIComponents();
        context.Services.AddSingleton(new DiscordPostClient(new HttpClient(new QueryRecorder(api, sent)) { BaseAddress = new Uri("https://example.test/") }));
        return new RecordedContext(context);
    }

    private sealed class RecordedContext(BunitContext context) : IDisposable
    {
        public IRenderedComponent<EventDiscordPost> Render() => context.Render<EventDiscordPost>(p => p.Add(c => c.EventId, EventId));

        public void Dispose() => context.Dispose();
    }

    private sealed class QueryRecorder(HttpMessageHandler inner, List<string> sent) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Add($"{request.Method.Method} {request.RequestUri!.PathAndQuery}");
            return base.SendAsync(request, cancellationToken);
        }
    }

    [TestMethod]
    public void AFailedRead_SaysSo_AndStillOffersTheButton()
    {
        api.Status(HttpMethod.Get, PostPath, HttpStatusCode.InternalServerError);

        var cut = Render();

        Assert.AreEqual("The Discord post could not be loaded. The server had a problem (HTTP 500). Try again.", Error(cut));
        Assert.AreEqual("Post to Discord", Button(cut).TextContent.Trim());
    }

    // The one tag in the details dialog: beside Copy announcement, for the Event the dialog shows.
    [TestMethod]
    public async Task TheDetailsDialog_ShowsTheButtonBesideCopyAnnouncement()
    {
        var kart = new GameEntity { Name = "Kart" };
        var prix = new ActivityEntity { Name = "Grand Prix", GameId = kart.Id };
        var night = new EventEntity { Id = EventId, Name = "Game night", Date = PostedAt.AddDays(3), Selections = [Pick(kart, prix)] };
        api.Json(HttpMethod.Get, "/api/events", new[] { night })
           .Json(HttpMethod.Get, "/api/games", new[] { kart })
           .Json(HttpMethod.Get, "/api/activities", new[] { prix })
           .Json(HttpMethod.Get, "/api/themes", Array.Empty<ThemeEntity>())
           .Json(HttpMethod.Get, "/api/holidays", Array.Empty<HolidayEntity>())
           .Json(HttpMethod.Get, PostPath, Posted());
        var page = harness.Render<Events>();
        page.WaitForRows(1);

        await RowButton(page, "Game night", "Details").ClickAsync(new());

        page.WaitForAssertion(() => Assert.AreEqual($"Posted to Discord {Local(PostedAt)}.", page.FormDialog().QuerySelector(".discord-post-status")?.TextContent.Trim()));
        var copy = page.FormDialog().Button("Copy announcement");
        Assert.AreSame(copy.ParentElement, page.FormDialog().QuerySelector(".discord-post")!.ParentElement, "in the same row as Copy announcement");
    }
}
