using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// Closing the vote (#306) over the post harness: the same tables, clock, token and fake Discord, with the vote's own
/// service (a seeded random source), route and timer. The fake answers the poll's message (expiry and results), its
/// End Poll route, and result messages posted to the poll channel, which it creates once per nonce when
/// <c>enforce_nonce</c> is true, as Discord does within its window. Every call is recorded.
/// </summary>
internal sealed class VoteHarness
{
    public const string PollMessage = "900000000000000102";
    public const string AnnouncementMessage = "900000000000000101";

    /// <summary>Discord's answer ids for the three seeded answers, in slot order: not 1, 2, 3 and not ascending.</summary>
    public static readonly int[] AnswerIds = [7, 3, 9];

    public PostHarness Post { get; } = new();
    public ListLogger<DiscordVoteService> ServiceLog { get; } = new();
    public ListLogger<DiscordVoteFunctions> RouteLog { get; } = new();
    public ListLogger<DiscordVoteTimerFunctions> TimerLog { get; } = new();
    public DiscordVoteService Service { get; private set; } = null!;
    public DiscordVoteFunctions Api { get; private set; } = null!;
    public DiscordVoteTimerFunctions Timer { get; private set; } = null!;

    /// <summary>The distinct result messages Discord created (a resend with a seen nonce makes none).</summary>
    public Dictionary<string, string> ResultMessages { get; } = [];

    private long _nextResult = 900000000000000800;

    public VoteHarness(int seed = 0)
    {
        UseSeed(seed);
        ResultPostsWork();
    }

    /// <summary>The poll channel creates result messages as Discord does (after a test made it refuse them).</summary>
    public void ResultPostsWork() => Discord.Reset(PostHarness.PollMessages).Generate(PostHarness.PollMessages, ResultCreated);

    public FakeDiscord Discord => Post.Discord;

    /// <summary>A fresh service, route and timer over the same tables, with a random source seeded with <paramref name="seed"/>.</summary>
    public void UseSeed(int seed)
    {
        Service = new DiscordVoteService(Post.Events, Post.Posts, Post.Tokens, Post.Client, Post.Clock, new Random(seed), ServiceLog);
        Api = new DiscordVoteFunctions(Service, RouteLog);
        Timer = new DiscordVoteTimerFunctions(Post.SettingsStore, Post.Tokens, Post.Events, Post.Posts, Service, TimerLog) { Clock = Post.Clock };
    }

    public static string MessagePath(string id = PollMessage) => $"channels/{Poll}/messages/{id}";
    public static string ExpirePath(string id = PollMessage) => $"channels/{Poll}/polls/{id}/expire";

    /// <summary>The calls that read who voted (Get Answer Voters). Closing a vote never makes one.</summary>
    public int VoterReads() => Discord.Requests.Count(r => r.Uri.AbsolutePath.Contains("/answers/", StringComparison.Ordinal));

    /// <summary>Result messages posted (every create in the poll channel, resends included).</summary>
    public int ResultPosts() => Discord.Count(PostHarness.PollMessages);

    /// <summary>
    /// An Event <paramref name="hoursAhead"/> hours from now with three Selections, posted with a poll whose answers
    /// are Discord's <see cref="AnswerIds"/> in slot order.
    /// </summary>
    public async Task<EventEntity> SeedPolledAsync(double hoursAhead = 23.5, string messageId = PollMessage)
    {
        var e = await Post.SeedEventAsync(hoursAhead, ("Kart", "Grand Prix"), ("Brawl", "Stock Battle"), ("Puzzle", "Tiles"));
        var row = new DiscordPostEntity
        {
            Id = e.Id, AnnouncementChannelId = Announcement, AnnouncementMessageId = AnnouncementMessage,
            PollChannelId = Poll, PollMessageId = messageId, PostedAt = PostHarness.Now.AddDays(-3),
        };
        row.SetAnswers(e.Selections.Select((s, i) => new DiscordPollAnswer(AnswerIds[i], s.Activity.Id)).ToList());
        Post.SeedPost(row);
        return e;
    }

    /// <summary>
    /// The poll as Get Channel Message answers it: the <paramref name="counts"/> (answer id and votes, in the order
    /// given; an answer left out has no votes), finalized or not, ended <paramref name="endedMinutesAgo"/> minutes ago
    /// (negative: still running). Its End Poll answers the same counts, ended now.
    /// </summary>
    public void PollShows((int Id, int Count)[] counts, bool finalized = true, double endedMinutesAgo = 30, string id = PollMessage)
    {
        var now = Post.Clock.Now;
        Discord.Reset(MessagePath(id)).Json(MessagePath(id), Message(id, counts, finalized, now.AddMinutes(-endedMinutesAgo)));
        Discord.Reset(ExpirePath(id)).Json(ExpirePath(id), Message(id, counts, finalized, now));
    }

    private static object Message(string id, (int Id, int Count)[] counts, bool finalized, DateTimeOffset expiry) => new
    {
        id, channel_id = Poll,
        poll = new
        {
            question = new { text = "Vote: what do we play at Game night?" },
            answers = AnswerIds.Select(a => new { answer_id = a, poll_media = new { text = $"answer {a}" } }).ToList(),
            expiry = expiry.ToString("O"),
            allow_multiselect = false,
            layout_type = 1,
            results = new { is_finalized = finalized, answer_counts = counts.Select(c => new { id = c.Id, count = c.Count, me_voted = false }).ToList() },
        },
    };

    // A result message: one per nonce while enforce_nonce is set (Discord returns the first within its window).
    private HttpResponseMessage ResultCreated(string? body)
    {
        var sent = JsonDocument.Parse(body ?? "{}").RootElement;
        var nonce = sent.TryGetProperty("nonce", out var n) ? n.GetString() : null;
        var enforced = sent.TryGetProperty("enforce_nonce", out var e) && e.GetBoolean();
        string id;
        lock (ResultMessages)
        {
            var existing = enforced && nonce is not null ? ResultMessages.FirstOrDefault(m => m.Value == nonce).Key : null;
            id = existing ?? Interlocked.Increment(ref _nextResult).ToString();
            if (existing is null) ResultMessages[id] = nonce ?? string.Empty;
        }
        var json = JsonSerializer.Serialize(new { id, channel_id = Poll });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    public Task<IActionResult> CloseAsync(Guid eventId) => Api.Close(new DefaultHttpContext().Request, eventId, CancellationToken.None);

    public EventEntity Event(Guid id) => Post.Events.GetAsync(id).GetAwaiter().GetResult()!;

    public DiscordPostEntity Row(Guid id) => Post.Stored(id)!;

    /// <summary>The text of the result messages posted, oldest first.</summary>
    public List<string> ResultTexts() => Post.Sent(PostHarness.PollMessages).Select(b => b.GetProperty("content").GetString()!).ToList();

    public string Logged() => string.Join("\n", ServiceLog.Entries.Concat(RouteLog.Entries).Concat(TimerLog.Entries)
        .Select(l => $"{l.Level} {l.Message} {l.Exception}")) + "\n" + Post.Logged();
}
