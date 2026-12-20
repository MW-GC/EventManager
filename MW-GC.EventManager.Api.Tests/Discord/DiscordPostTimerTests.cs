using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// Automation (#305): every 15 minutes, never on start. It does nothing unless Automation is on and a token and both
/// channels are saved; it posts Events with no post that start between 25 hours and 7 days from now and have
/// Selections, at most 5 per run, soonest first, through the button's own service.
/// </summary>
[TestClass]
public sealed class DiscordPostTimerTests
{
    private readonly PostHarness h = new();

    public DiscordPostTimerTests() => h.Settings(automation: true);

    private static TimerTriggerAttribute Trigger() =>
        typeof(DiscordPostTimerFunctions).GetMethod(nameof(DiscordPostTimerFunctions.Run))!
            .GetParameters().Select(p => p.GetCustomAttribute<TimerTriggerAttribute>()).Single(a => a is not null)!;

    private int Announcements() => h.Discord.Count(PostHarness.AnnouncementMessages);

    [TestMethod]
    public void ItRunsEvery15MinutesInUtc_AndNeverWhenTheHostStarts_WithNoHttpTrigger()
    {
        Assert.AreEqual("0 */15 * * * *", Trigger().Schedule);
        Assert.IsFalse(Trigger().RunOnStartup);
        var function = Assert.ContainsSingle(typeof(DiscordPostTimerFunctions).GetMethods().Where(m => m.GetCustomAttribute<FunctionAttribute>() is not null));
        Assert.AreEqual("PostDueEventsToDiscord", function.GetCustomAttribute<FunctionAttribute>()!.Name);
        Assert.IsFalse(function.GetParameters().Any(p => p.GetCustomAttribute<HttpTriggerAttribute>() is not null));
        Assert.AreEqual(TimeSpan.FromDays(7), DiscordPostTimerFunctions.AutomationWindow);
    }

    [TestMethod]
    public async Task WithAutomationOff_ItPostsNothing_AndLogsWhy()
    {
        h.Settings(automation: false);
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
        StringAssert.Contains(h.Logged(), "Discord Automation did nothing: Automation is off.");
    }

    [TestMethod]
    public async Task WithNoSettingsRow_ItPostsNothing()
    {
        h.SettingsRows.Clear();
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task WithNoToken_ItPostsNothing()
    {
        h.Tokens.Token = null;
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
        StringAssert.Contains(h.Logged(), "no bot token is stored.");
    }

    [TestMethod]
    [DataRow("", Poll)]
    [DataRow(Announcement, "")]
    public async Task WithAChannelNotSaved_ItPostsNothing(string announcement, string poll)
    {
        h.Settings(announcement, poll, automation: true);
        await h.SeedEventAsync(72);

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.IsEmpty(h.Discord.Requests);
    }

    [TestMethod]
    public async Task ItPostsADueEvent_ThroughTheButtonsService()
    {
        var e = await h.SeedEventAsync(72);

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));
        var row = h.Stored(e.Id)!;
        Assert.AreNotEqual("", row.PollMessageId);
        Assert.AreEqual(DiscordPostPlan.Nonce(e.Id, 'a', 0), Assert.ContainsSingle(h.Sent(PostHarness.AnnouncementMessages)).GetProperty("nonce").GetString());
    }

    [TestMethod]
    public async Task ItSkipsEventsAlreadyPosted_TooClose_TooFar_Past_OrNotRolled()
    {
        var posted = await h.SeedEventAsync(72);
        h.SeedPost(new DiscordPostEntity { Id = posted.Id, AnnouncementMessageId = "900000000000000123", PostedAt = PostHarness.Now });
        var incomplete = await h.SeedEventAsync(80);
        h.SeedPost(new DiscordPostEntity { Id = incomplete.Id, AnnouncementMessageId = "900000000000000124" });
        await h.SeedEventAsync(24.99);
        await h.SeedEventAsync(7 * 24 + 0.01);
        await h.SeedEventAsync(-1);
        var empty = await h.SeedEventAsync(72, []);
        var atTheEdges = new[] { await h.SeedEventAsync(25), await h.SeedEventAsync(7 * 24) };

        Assert.AreEqual(2, await h.Timer.RunOnceAsync(CancellationToken.None));

        CollectionAssert.AreEquivalent(new[] { posted.Id, incomplete.Id, atTheEdges[0].Id, atTheEdges[1].Id }, h.PostRows.Values.Select(r => r.Id).ToArray());
        Assert.AreEqual(2, Announcements());
        var log = h.Logged();
        StringAssert.Contains(log, $"skipped Event {empty.Id}: its Selections are not rolled yet.");
        StringAssert.Contains(log, "it starts in under 25 hours.");
    }

    [TestMethod]
    public async Task ItPostsAtMostFivePerRun_SoonestFirst_AndTheRestNextRun()
    {
        var events = new List<Guid>();
        foreach (var hours in new[] { 100.0, 30, 90, 40, 80, 50, 70 })
            events.Add((await h.SeedEventAsync(hours)).Id);

        Assert.AreEqual(5, await h.Timer.RunOnceAsync(CancellationToken.None));
        CollectionAssert.AreEquivalent(new[] { events[1], events[3], events[5], events[6], events[4] }, h.PostRows.Keys.Select(Guid.Parse).ToArray());
        StringAssert.Contains(h.Logged(), "posted 5 Events this run; 2 more wait for the next runs.");

        Assert.AreEqual(2, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.HasCount(7, h.PostRows);
        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));
        Assert.AreEqual(7, Announcements());
    }

    [TestMethod]
    public async Task AFailedPost_IsLogged_WithoutTheToken_AndTheRunGoesOn()
    {
        var first = await h.SeedEventAsync(30);
        await h.SeedEventAsync(40);
        h.Discord.Reset(PostHarness.AnnouncementMessages)
            .Answer(PostHarness.AnnouncementMessages, System.Net.HttpStatusCode.Unauthorized)
            .Json(PostHarness.AnnouncementMessages, new { id = "900000000000000999" });

        Assert.AreEqual(1, await h.Timer.RunOnceAsync(CancellationToken.None));

        var log = h.Logged();
        StringAssert.Contains(log, $"did not post Event {first.Id} (Failed)");
        Assert.DoesNotContain(Token, log);
    }

    [TestMethod]
    public async Task ATokenStoreThatThrows_EndsTheRun_LoggingOnlyTheExceptionType()
    {
        await h.SeedEventAsync(72);
        h.Tokens.Failure = new InvalidOperationException($"vault said {Token}");

        Assert.AreEqual(0, await h.Timer.RunOnceAsync(CancellationToken.None));

        StringAssert.Contains(h.Logged(), "Discord Automation failed (InvalidOperationException).");
        Assert.DoesNotContain(Token, h.Logged());
        Assert.IsEmpty(h.Discord.Requests);
    }
}
