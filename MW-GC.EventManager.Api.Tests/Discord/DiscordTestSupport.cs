using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using Moq;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Functions;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>Ids and the token the Discord tests share. The token is distinctive, so a leak is easy to find.</summary>
internal static class DiscordIdsForTests
{
    public const string Token = "MTk4NjIy.LEAKME-bot_token.secretPart0123";
    public const string Guild = "111111111111111111";
    public const string Announcement = "222222222222222222";
    public const string Poll = "333333333333333333";
    public const string Bot = "444444444444444444";
    public const string OtherGuild = "555555555555555555";
}

/// <summary>
/// Discord as a fake <see cref="HttpMessageHandler"/>: each path (relative to <c>/api/v10/</c>) answers from its own
/// queue, the last answer repeating; an unknown path is a 404. Every request is recorded with the headers the tests
/// check. Nothing reaches the network.
/// </summary>
internal sealed class FakeDiscord : HttpMessageHandler
{
    private readonly Dictionary<string, Queue<Func<HttpResponseMessage>>> _answers = new();
    private readonly Dictionary<string, (TaskCompletionSource Arrived, TaskCompletionSource Release)> _holds = new();

    /// <summary>Every request, with its body (#305: message creates carry one).</summary>
    public List<(Uri Uri, HttpMethod Method, string? Authorization, string? UserAgent, string? Body)> Requests { get; } = [];

    /// <summary>
    /// Holds the next request to <paramref name="path"/> (relative to <c>/api/v10/</c>) until the test releases it:
    /// <c>Arrived</c> completes when it comes in, and it is answered once <c>Release</c> is completed. Later requests to
    /// the path are not held.
    /// </summary>
    public (TaskCompletionSource Arrived, TaskCompletionSource Release) Hold(string path)
    {
        var hold = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _holds[path] = hold;
        return hold;
    }

    /// <summary>The bodies sent to one path, oldest first.</summary>
    public List<string> Bodies(string path) =>
        Requests.Where(r => r.Uri.AbsolutePath == "/api/v10/" + path && r.Body is not null).Select(r => r.Body!).ToList();

    public FakeDiscord Answer(string path, HttpStatusCode status, string body = "{}", Action<HttpResponseMessage>? headers = null)
    {
        if (!_answers.TryGetValue(path, out var queue)) _answers[path] = queue = new();
        queue.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            headers?.Invoke(response);
            return response;
        });
        return this;
    }

    public FakeDiscord Json(string path, object body) => Answer(path, HttpStatusCode.OK, JsonSerializer.Serialize(body));

    /// <summary>
    /// Queues an answer built anew from each request's body (it repeats when it is the last one), such as a created
    /// message with a fresh id that echoes the poll it was sent.
    /// </summary>
    public FakeDiscord Generate(string path, Func<string?, HttpResponseMessage> answer)
    {
        if (!_generated.TryGetValue(path, out var queue)) _generated[path] = queue = new();
        queue.Enqueue(answer);
        return this;
    }

    private readonly Dictionary<string, Queue<Func<string?, HttpResponseMessage>>> _generated = new();

    /// <summary>Forgets the answers queued for one path, so the next <see cref="Answer"/> replaces them.</summary>
    public FakeDiscord Reset(string path)
    {
        _answers.Remove(path);
        _generated.Remove(path);
        return this;
    }

    public FakeDiscord Throws(string path)
    {
        if (!_answers.TryGetValue(path, out var queue)) _answers[path] = queue = new();
        queue.Enqueue(() => throw new HttpRequestException("Connection refused (discord.com:443)"));
        return this;
    }

    /// <summary>Every path the check reads, answered as for a bot with every permission it needs in the saved server.</summary>
    public FakeDiscord AllGood(ulong channelBits = Bits.AllChannel, ulong guildBits = Bits.ManageEvents, ulong pollBits = Bits.AllPoll)
    {
        Json("users/@me", new { id = DiscordIdsForTests.Bot, username = "EventBot" });
        Json($"guilds/{DiscordIdsForTests.Guild}", new { id = DiscordIdsForTests.Guild, name = "Game Club" });
        Json($"channels/{DiscordIdsForTests.Announcement}", new { id = DiscordIdsForTests.Announcement, name = "announcements", guild_id = DiscordIdsForTests.Guild });
        Json($"channels/{DiscordIdsForTests.Poll}", new { id = DiscordIdsForTests.Poll, name = "votes", guild_id = DiscordIdsForTests.Guild });
        Json($"guilds/{DiscordIdsForTests.Guild}/permissions/member/{DiscordIdsForTests.Bot}", new { permissions = guildBits.ToString() });
        Json($"channels/{DiscordIdsForTests.Announcement}/permissions/member/{DiscordIdsForTests.Bot}", new { permissions = channelBits.ToString() });
        Json($"channels/{DiscordIdsForTests.Poll}/permissions/member/{DiscordIdsForTests.Bot}", new { permissions = pollBits.ToString() });
        return this;
    }

    public int Count(string path) => Requests.Count(r => r.Uri.AbsolutePath == "/api/v10/" + path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
            Requests.Add((request.RequestUri!, request.Method, request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("User-Agent", out var agents) ? string.Join(" ", agents) : null, body));
        var path = request.RequestUri!.AbsolutePath["/api/v10/".Length..];
        if (_holds.Remove(path, out var hold))
        {
            hold.Arrived.TrySetResult();
            await hold.Release.Task;
        }
        if (_generated.TryGetValue(path, out var made) && made.Count > 0)
            return (made.Count > 1 ? made.Dequeue() : made.Peek())(body);
        if (!_answers.TryGetValue(path, out var queue) || queue.Count == 0)
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"message\":\"Unknown\",\"code\":0}") };
        var answer = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
        return answer();
    }
}

/// <summary>The permission bits as Discord's docs give them, written out as literals (never from the production constants).</summary>
internal static class Bits
{
    public const ulong Administrator = 0x8;
    public const ulong ViewChannel = 0x400;
    public const ulong SendMessages = 0x800;
    public const ulong EmbedLinks = 0x4000;
    public const ulong ManageEvents = 0x200000000;
    public const ulong SendPolls = 0x2000000000000;
    public const ulong AllChannel = ViewChannel | SendMessages | EmbedLinks | SendPolls;
    public const ulong ReadMessageHistory = 0x10000;

    /// <summary>The poll channel's: the above and Read Message History (#306).</summary>
    public const ulong AllPoll = AllChannel | ReadMessageHistory;
}

/// <summary>A token store in memory. <see cref="Failure"/>, when set, is thrown by every call (a vault that is down).</summary>
internal sealed class MemoryTokenStore : IBotTokenStore
{
    public string? Token { get; set; }
    public Exception? Failure { get; set; }

    public Task<string?> GetAsync(CancellationToken ct) => Failure is null ? Task.FromResult(Token) : throw Failure;

    public Task<bool> IsSetAsync(CancellationToken ct) => Failure is null ? Task.FromResult(Token is not null) : throw Failure;

    public Task SetAsync(string token, CancellationToken ct)
    {
        if (Failure is not null) throw Failure;
        Token = token;
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken ct)
    {
        if (Failure is not null) throw Failure;
        Token = null;
        return Task.CompletedTask;
    }
}

/// <summary>
/// <see cref="DiscordFunctions"/> over the in-memory settings table, a <see cref="MemoryTokenStore"/> and the fake
/// Discord, with a recording logger. <see cref="Delays"/> records the waits the client asked for instead of sleeping.
/// </summary>
internal sealed class DiscordHarness
{
    public ConcurrentDictionary<string, DiscordSettingsEntity> Rows { get; } = new();
    public MemoryTokenStore Tokens { get; } = new();
    public FakeDiscord Discord { get; } = new();
    public List<TimeSpan> Delays { get; } = [];
    public ListLogger<DiscordFunctions> Log { get; } = new();
    public Mock<TableClient> Table { get; }
    public DiscordClient Client { get; }
    public DiscordFunctions Api { get; }

    public DiscordHarness()
    {
        Table = TableMocks.Table(Rows);
        var service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(DiscordSettingsStore.Table)).Returns(Table.Object);
        Client = NewClient(Discord, Tokens, Delays);
        Api = new DiscordFunctions(new DiscordSettingsStore(service.Object), Tokens, new DiscordConnectionCheck(Client, Tokens), Log);
    }

    public static DiscordClient NewClient(FakeDiscord discord, IBotTokenStore tokens, List<TimeSpan> delays) =>
        new(new HttpClient(discord), tokens, (wait, _) =>
        {
            delays.Add(wait);
            return Task.CompletedTask;
        });

    /// <summary>Stores the settings row directly, as if the API had saved it.</summary>
    public DiscordSettingsEntity Seed(string guild = DiscordIdsForTests.Guild, string announcement = DiscordIdsForTests.Announcement,
        string poll = DiscordIdsForTests.Poll, bool automation = false)
    {
        var row = new DiscordSettingsEntity
        {
            Id = DiscordSettingsStore.RowId, PartitionKey = DiscordSettingsStore.Partition, GuildId = guild,
            AnnouncementChannelId = announcement, PollChannelId = poll, AutomationEnabled = automation, ETag = TableMocks.NextETag(),
        };
        Rows[row.RowKey] = row;
        return row;
    }

    /// <summary>Every log line written so far, as one string.</summary>
    public string Logged() => string.Join("\n", Log.Entries.Select(e => $"{e.Level} {e.Message} {e.Exception}"));
}
