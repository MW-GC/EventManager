using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>A clock that stands still until a test moves it.</summary>
internal sealed class PostClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>
/// The posting side of Discord (#305) over in-memory tables and the fake Discord: the Events table, the
/// <c>DiscordPosts</c> table, the settings row, a token, and the routes and timer over one <see cref="DiscordPostService"/>.
/// The posts table hands out copies, as storage does, so two callers never share one row object, and every write is
/// conditional on the ETag. Created messages get ids from 900000000000000001 up; a poll's answers get the ids in
/// <see cref="AnswerIds"/>, so a test can tell Discord's ids from positions.
/// </summary>
internal sealed class PostHarness
{
    public static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    public ConcurrentDictionary<string, TableEntity> EventRows { get; } = new();
    public ConcurrentDictionary<string, DiscordPostEntity> PostRows { get; } = new();
    public ConcurrentDictionary<string, DiscordSettingsEntity> SettingsRows { get; } = new();
    public MemoryTokenStore Tokens { get; } = new() { Token = Token };
    public FakeDiscord Discord { get; } = new();
    public PostClock Clock { get; } = new(Now);
    public ListLogger<DiscordPostService> ServiceLog { get; } = new();
    public ListLogger<DiscordPostFunctions> RouteLog { get; } = new();
    public ListLogger<DiscordPostTimerFunctions> TimerLog { get; } = new();
    public TableStore<EventEntity> Events { get; }
    public TableStore<DiscordPostEntity> Posts { get; }
    public DiscordSettingsStore SettingsStore { get; }
    public DiscordClient Client { get; }
    public DiscordPostService Service { get; }
    public DiscordPostFunctions Api { get; }
    public DiscordPostTimerFunctions Timer { get; }

    /// <summary>Discord's answer ids for the next poll, by answer position. Not 1, 2, 3 on purpose.</summary>
    public List<int> AnswerIds { get; set; } = [7, 3, 9, 4, 8, 2, 6, 5, 1, 10];

    /// <summary>Runs before every write to the posts table, with the kind of write ("add", "update", "delete").</summary>
    public Action<string>? BeforePostWrite { get; set; }

    /// <summary>Runs before every conditional update of an Event row (#306: the Winner's write).</summary>
    public Action? BeforeEventUpdate { get; set; }

    /// <summary>How many updates of the posts table were refused because their cancellation token was cancelled.</summary>
    public int CancelledWrites => Volatile.Read(ref _cancelledWrites);

    private long _nextMessage = 900000000000000000;
    private int _cancelledWrites;

    public PostHarness()
    {
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(TableNames.Events)).Returns(EventTable().Object);
        service.Setup(s => s.GetTableClient(TableNames.DiscordPosts)).Returns(PostTable().Object);
        service.Setup(s => s.GetTableClient(DiscordSettingsStore.Table)).Returns(TableMocks.Table(SettingsRows).Object);
        Events = new TableStore<EventEntity>(service.Object, TableNames.Events, TableNames.EventPartition);
        Posts = new TableStore<DiscordPostEntity>(service.Object, TableNames.DiscordPosts, TableNames.DiscordPostPartition);
        SettingsStore = new DiscordSettingsStore(service.Object);
        Client = DiscordHarness.NewClient(Discord, Tokens, []);
        Service = new DiscordPostService(Events, Posts, SettingsStore, Tokens, Client, Clock, ServiceLog);
        Api = new DiscordPostFunctions(Posts, Service, RouteLog);
        Timer = new DiscordPostTimerFunctions(SettingsStore, Tokens, Events, Posts, Service, TimerLog) { Clock = Clock };
        Settings();
        Discord.Generate(AnnouncementMessages, _ => Created(Announcement, null));
        Discord.Generate(PollMessages, body => Created(Poll, body));
    }

    public static string AnnouncementMessages => $"channels/{Announcement}/messages";
    public static string PollMessages => $"channels/{Poll}/messages";

    public static string Message(string channel, string id) => $"channels/{channel}/messages/{id}";

    /// <summary>Saves the settings row: both channels, Automation and closing votes automatically (#306) as given.</summary>
    public void Settings(string announcement = Announcement, string poll = Poll, bool automation = false, bool closeVote = false) =>
        SettingsRows[DiscordSettingsStore.RowId.ToString("D")] = new DiscordSettingsEntity
        {
            Id = DiscordSettingsStore.RowId, PartitionKey = DiscordSettingsStore.Partition, GuildId = Guild,
            AnnouncementChannelId = announcement, PollChannelId = poll, AutomationEnabled = automation, CloseVoteAutomation = closeVote,
            ETag = TableMocks.NextETag(),
        };

    /// <summary>Stores an Event <paramref name="hoursAhead"/> hours from <see cref="Now"/> with one Selection per pair.</summary>
    public async Task<EventEntity> SeedEventAsync(double hoursAhead, params (string Game, string Activity)[] picks)
    {
        var e = new EventEntity
        {
            Name = "Game night",
            Date = Now.AddHours(hoursAhead),
            UniqueGamesOnly = false,
            Selections = picks.Select(p =>
            {
                var gameId = Guid.NewGuid();
                return new Selection { Game = new Game { Id = gameId, Name = p.Game }, Activity = new Activity { GameId = gameId, Name = p.Activity } };
            }).ToList(),
        };
        await Events.UpsertAsync(e);
        return e;
    }

    public Task<EventEntity> SeedEventAsync(double hoursAhead = 72) =>
        SeedEventAsync(hoursAhead, ("Kart", "Grand Prix"), ("Brawl", "Stock Battle"), ("Puzzle", "Tiles"));

    public DiscordPostEntity? Stored(Guid eventId) => PostRows.TryGetValue(eventId.ToString("D"), out var row) ? Copy(row) : null;

    /// <summary>Stores a post row directly, as if an earlier post had written it.</summary>
    public void SeedPost(DiscordPostEntity row)
    {
        row.PartitionKey = TableNames.DiscordPostPartition;
        row.ETag = TableMocks.NextETag();
        PostRows[row.RowKey] = Copy(row);
    }

    public Task<IActionResult> PostAsync(Guid eventId, bool replace = false)
    {
        var context = new DefaultHttpContext();
        if (replace) context.Request.QueryString = new QueryString("?replace=true");
        return Api.Post(context.Request, eventId, CancellationToken.None);
    }

    public Task<IActionResult> GetAsync(Guid eventId) => Api.Get(new DefaultHttpContext().Request, eventId, CancellationToken.None);

    /// <summary>The message creates sent to one channel's messages path, parsed.</summary>
    public List<JsonElement> Sent(string path) => Discord.Bodies(path).Select(b => JsonDocument.Parse(b).RootElement).ToList();

    /// <summary>Every log line of the service, the route and the timer, as one string.</summary>
    public string Logged() => string.Join("\n", ServiceLog.Entries.Concat(RouteLog.Entries).Concat(TimerLog.Entries)
        .Select(e => $"{e.Level} {e.Message} {e.Exception}"));

    // A created message: a fresh id, its channel, and for a poll its answers with the ids in AnswerIds.
    private HttpResponseMessage Created(string channel, string? body)
    {
        var id = Interlocked.Increment(ref _nextMessage).ToString();
        object? poll = null;
        if (body is not null && JsonDocument.Parse(body).RootElement.TryGetProperty("poll", out var sent) && sent.ValueKind == JsonValueKind.Object)
            poll = new
            {
                answers = sent.GetProperty("answers").EnumerateArray()
                    .Select((a, i) => new { answer_id = AnswerIds[i], poll_media = new { text = a.GetProperty("poll_media").GetProperty("text").GetString() } })
                    .ToList(),
            };
        var json = JsonSerializer.Serialize(new { id, channel_id = channel, poll });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    // The Events table as TableMocks keeps it, with the BeforeEventUpdate hook in front of its conditional update.
    private Mock<TableClient> EventTable()
    {
        var table = TableMocks.Table(EventRows);
        table.Setup(t => t.UpdateEntityAsync(It.IsAny<TableEntity>(), It.IsAny<ETag>(), TableUpdateMode.Replace, It.IsAny<CancellationToken>()))
            .Returns((TableEntity row, ETag ifMatch, TableUpdateMode _, CancellationToken _) =>
            {
                BeforeEventUpdate?.Invoke();
                lock (EventRows)
                {
                    if (!EventRows.TryGetValue(row.RowKey, out var current)) throw new RequestFailedException(404, "Missing", "ResourceNotFound", null);
                    if (ifMatch != ETag.All && ifMatch != current.ETag) throw new RequestFailedException(412, "Stale", "UpdateConditionNotSatisfied", null);
                    row.ETag = TableMocks.NextETag();
                    EventRows[row.RowKey] = row;
                    return Task.FromResult<Response>(new StorageResponse(row.ETag));
                }
            });
        return table;
    }

    // The DiscordPosts table: copies in and out, conditional writes, and the BeforePostWrite hook.
    private Mock<TableClient> PostTable()
    {
        var table = new Mock<TableClient>();
        table.Setup(t => t.GetEntityAsync<DiscordPostEntity>(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string id, IEnumerable<string> _, CancellationToken _) => PostRows.TryGetValue(id, out var row)
                ? Response.FromValue(Copy(row), Mock.Of<Response>())
                : throw new RequestFailedException(404, "Missing", "ResourceNotFound", null));
        table.Setup(t => t.QueryAsync(It.IsAny<Expression<Func<DiscordPostEntity, bool>>>(), It.IsAny<int?>(), It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((Expression<Func<DiscordPostEntity, bool>> filter, int? _, IEnumerable<string> _, CancellationToken _) =>
                AsyncPageable<DiscordPostEntity>.FromPages([Page<DiscordPostEntity>.FromValues(
                    PostRows.Values.Where(filter.Compile()).Select(Copy).ToList(), null, Mock.Of<Response>())]));
        table.Setup(t => t.AddEntityAsync(It.IsAny<DiscordPostEntity>(), It.IsAny<CancellationToken>()))
            .Returns((DiscordPostEntity row, CancellationToken _) =>
            {
                BeforePostWrite?.Invoke("add");
                var stored = Copy(row);
                stored.ETag = TableMocks.NextETag();
                if (!PostRows.TryAdd(row.RowKey, stored)) throw new RequestFailedException(409, "Entity already exists", "EntityAlreadyExists", null);
                return Task.FromResult<Response>(new StorageResponse(stored.ETag));
            });
        table.Setup(t => t.UpdateEntityAsync(It.IsAny<DiscordPostEntity>(), It.IsAny<ETag>(), TableUpdateMode.Replace, It.IsAny<CancellationToken>()))
            .Returns((DiscordPostEntity row, ETag ifMatch, TableUpdateMode _, CancellationToken ct) =>
            {
                BeforePostWrite?.Invoke("update");
                // As storage does: a write whose token is cancelled is not sent, and throws.
                if (ct.IsCancellationRequested) Interlocked.Increment(ref _cancelledWrites);
                ct.ThrowIfCancellationRequested();
                lock (PostRows)
                {
                    if (!PostRows.TryGetValue(row.RowKey, out var current)) throw new RequestFailedException(404, "Missing", "ResourceNotFound", null);
                    if (ifMatch != ETag.All && ifMatch != current.ETag) throw new RequestFailedException(412, "Stale", "UpdateConditionNotSatisfied", null);
                    var stored = Copy(row);
                    stored.ETag = TableMocks.NextETag();
                    PostRows[row.RowKey] = stored;
                    return Task.FromResult<Response>(new StorageResponse(stored.ETag));
                }
            });
        table.Setup(t => t.DeleteEntityAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ETag>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string id, ETag _, CancellationToken _) =>
            {
                BeforePostWrite?.Invoke("delete");
                PostRows.TryRemove(id, out _);
                return Task.FromResult<Response>(new StorageResponse());
            });
        return table;
    }

    public static DiscordPostEntity Copy(DiscordPostEntity row) => new()
    {
        Id = row.Id, PartitionKey = row.PartitionKey, ETag = row.ETag, Timestamp = row.Timestamp,
        AnnouncementChannelId = row.AnnouncementChannelId, AnnouncementMessageId = row.AnnouncementMessageId,
        PollChannelId = row.PollChannelId, PollMessageId = row.PollMessageId, PostedAt = row.PostedAt, ClaimedAt = row.ClaimedAt,
        NoPollReason = row.NoPollReason, PollAnswers = row.PollAnswers, Generation = row.Generation,
        ClosedAt = row.ClosedAt, ResultMessageId = row.ResultMessageId, ResultNote = row.ResultNote,
        PickedActivityId = row.PickedActivityId, PickedVotes = row.PickedVotes, PickedName = row.PickedName,
    };
}

/// <summary>Reads a route's answer: its status and its <see cref="DiscordPost"/> body.</summary>
internal static class PostResults
{
    public static int Status(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new AssertFailedException($"Unexpected result {result.GetType().Name}"),
    };

    public static DiscordPost Body(IActionResult result) =>
        Assert.IsInstanceOfType<DiscordPost>(Assert.IsInstanceOfType<ObjectResult>(result).Value);

    /// <summary>The body as the page receives it (JSON).</summary>
    public static string Json(IActionResult result) =>
        JsonSerializer.Serialize(Assert.IsInstanceOfType<ObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
}
