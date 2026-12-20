using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>Why a Discord call did not return what was asked for.</summary>
internal enum DiscordFailure
{
    /// <summary>No bot token is stored. Nothing was sent.</summary>
    TokenMissing,

    /// <summary>The token store could not be read (the vault or the table is down or refuses the API). Nothing was sent.</summary>
    TokenUnavailable,

    /// <summary>Discord answered 401: the token is wrong, reset or revoked.</summary>
    TokenRejected,

    /// <summary>Discord answered 403: the bot is not allowed to see or do this.</summary>
    MissingAccess,

    /// <summary>Discord answered 404, or the id is not a Discord id (then nothing was sent).</summary>
    NotFound,

    /// <summary>Discord answered 429 and the one retry did not help, or the wait it asked for is too long.</summary>
    RateLimited,

    /// <summary>Discord answered 400 to a message write (#305): it refused the payload as invalid.</summary>
    BadPayload,

    /// <summary>Discord answered 5xx, or could not be reached in time.</summary>
    Transient,

    /// <summary>Any other answer: the request was refused or the response could not be read.</summary>
    Unexpected,
}

/// <summary>One Discord call's outcome: the value, or the failure with a plain message (never the token).</summary>
internal sealed record DiscordResult<T>(T? Value, DiscordFailure? Failure, string Message) where T : class
{
    public bool Ok => Failure is null && Value is not null;

    public static DiscordResult<T> Success(T value) => new(value, null, "OK");

    public static DiscordResult<T> Failed(DiscordFailure failure, string message) => new(null, failure, message);
}

internal sealed record DiscordUser(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("username")] string Username);

internal sealed record DiscordGuild(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name);

internal sealed record DiscordChannel(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("guild_id")] string? GuildId);

/// <summary>A computed permission bit set, as Discord sends it (a stringified integer).</summary>
internal sealed record DiscordPermissions([property: JsonPropertyName("permissions")] string Permissions)
{
    public ulong Bits => ulong.TryParse(Permissions, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) ? bits : 0;
}

/// <summary>
/// The Discord REST API v10 for the bot (#304): read-only calls for the connection check, and (#305, in
/// <c>DiscordMessages.cs</c>) creating and deleting a message. Scheduled events come with #307. Every request carries
/// <c>Authorization: Bot &lt;token&gt;</c> (read from
/// <see cref="IBotTokenStore"/> for each call, so a replaced token applies at once) and the User-Agent Discord asks
/// bots to send. The token goes only into that header: never into a URL, a log line or a message.
/// <para>
/// Rate limits: a 429 is retried once, after the <c>retry_after</c> seconds Discord sends (the body's field, else the
/// <c>Retry-After</c> header). A wait longer than <see cref="MaxRetryDelay"/> is not waited for inside a request: the
/// call fails as <see cref="DiscordFailure.RateLimited"/> at once and names the wait.
/// </para>
/// </summary>
internal sealed partial class DiscordClient
{
    public static readonly Uri BaseAddress = new("https://discord.com/api/v10/");
    public const string UserAgent = "DiscordBot (https://github.com/MW-GC/EventManager, 1.0)";
    public static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    // When a 429 says nothing about the wait (no body field, no header).
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(1);
    private const double LongestWaitSeconds = 86_400;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Request bodies: Discord's snake_case names come from each property's JsonPropertyName; an optional field left
    // null is not sent at all.
    private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly IBotTokenStore _tokens;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public DiscordClient(HttpClient http, IBotTokenStore tokens) : this(http, tokens, Task.Delay) { }

    /// <summary>For tests: <paramref name="delay"/> stands in for the wait before the retry, so no test sleeps.</summary>
    internal DiscordClient(HttpClient http, IBotTokenStore tokens, Func<TimeSpan, CancellationToken, Task> delay)
    {
        _http = http;
        _http.BaseAddress ??= BaseAddress;
        _tokens = tokens;
        _delay = delay;
    }

    /// <summary><c>GET /users/@me</c>: the bot's own user. The token check: a 401 here means the token is wrong.</summary>
    public Task<DiscordResult<DiscordUser>> GetCurrentUserAsync(CancellationToken ct) =>
        GetAsync<DiscordUser>("users/@me", "bot user", ct);

    /// <summary><c>GET /guilds/{guild.id}</c>.</summary>
    public Task<DiscordResult<DiscordGuild>> GetGuildAsync(string guildId, CancellationToken ct) =>
        WithId<DiscordGuild>(guildId, "server", id => $"guilds/{id}", ct);

    /// <summary><c>GET /channels/{channel.id}</c>: the channel, and the server it belongs to.</summary>
    public Task<DiscordResult<DiscordChannel>> GetChannelAsync(string channelId, CancellationToken ct) =>
        WithId<DiscordChannel>(channelId, "channel", id => $"channels/{id}", ct);

    /// <summary>
    /// <c>GET /guilds/{guild.id}/permissions/member/{user.id}</c>: the member's computed server permissions (its roles
    /// combined with @everyone, no channel overwrites).
    /// </summary>
    public Task<DiscordResult<DiscordPermissions>> GetGuildPermissionsAsync(string guildId, string userId, CancellationToken ct) =>
        WithIds<DiscordPermissions>(guildId, userId, "server permissions", (g, u) => $"guilds/{g}/permissions/member/{u}", ct);

    /// <summary>
    /// <c>GET /channels/{channel.id}/permissions/member/{user.id}</c>: the member's computed permissions in the channel,
    /// its roles and the channel's overwrites included. Discord answers it only when the member can view the channel.
    /// </summary>
    public Task<DiscordResult<DiscordPermissions>> GetChannelPermissionsAsync(string channelId, string userId, CancellationToken ct) =>
        WithIds<DiscordPermissions>(channelId, userId, "channel permissions", (c, u) => $"channels/{c}/permissions/member/{u}", ct);

    // An id goes into the URL only when it is a snowflake (digits), so nothing else can reach a path.
    private Task<DiscordResult<T>> WithId<T>(string id, string what, Func<string, string> path, CancellationToken ct) where T : class =>
        DiscordIds.IsSnowflake(id)
            ? GetAsync<T>(path(id), what, ct)
            : Task.FromResult(DiscordResult<T>.Failed(DiscordFailure.NotFound, $"The {what} id is not a Discord id."));

    private Task<DiscordResult<T>> WithIds<T>(string id, string userId, string what, Func<string, string, string> path, CancellationToken ct)
        where T : class =>
        DiscordIds.IsSnowflake(id) && DiscordIds.IsSnowflake(userId)
            ? GetAsync<T>(path(id, userId), what, ct)
            : Task.FromResult(DiscordResult<T>.Failed(DiscordFailure.NotFound, $"The {what} could not be read: an id is not a Discord id."));

    private Task<DiscordResult<T>> GetAsync<T>(string path, string what, CancellationToken ct) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, what, ct);

    /// <summary>
    /// One call: reads the token, sends (with the one 429 retry), and reads the answer. A success with no body (a
    /// delete's 204) is <see cref="DiscordNoContent.Instance"/> when <typeparamref name="T"/> is
    /// <see cref="DiscordNoContent"/>. <paramref name="body"/> is serialised for each send, so a retry sends it again.
    /// </summary>
    private async Task<DiscordResult<T>> SendAsync<T>(HttpMethod method, string path, object? body, string what, CancellationToken ct)
        where T : class
    {
        string? token;
        try
        {
            token = await _tokens.GetAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The store's exception is dropped on purpose: its text is not ours to show or log.
            return DiscordResult<T>.Failed(DiscordFailure.TokenUnavailable, "The bot token could not be read from its store. Try again shortly.");
        }
        if (token is null) return DiscordResult<T>.Failed(DiscordFailure.TokenMissing, "No bot token is stored.");

        try
        {
            using var response = await SendWithRetryAsync(() => Request(method, path, body, token), ct);
            if (response.IsSuccessStatusCode)
            {
                if (typeof(T) == typeof(DiscordNoContent)) return DiscordResult<T>.Success((T)(object)DiscordNoContent.Instance);
                var value = await response.Content.ReadFromJsonAsync<T>(Json, ct);
                return value is null
                    ? DiscordResult<T>.Failed(DiscordFailure.Unexpected, $"Discord sent an empty answer for the {what}.")
                    : DiscordResult<T>.Success(value);
            }
            return Map<T>(response, what, write: method != HttpMethod.Get);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return DiscordResult<T>.Failed(DiscordFailure.Transient, "Could not reach Discord. Try again shortly.");
        }
        catch (JsonException)
        {
            return DiscordResult<T>.Failed(DiscordFailure.Unexpected, $"Discord sent an answer for the {what} that could not be read.");
        }
    }

    // One send, and one more after the wait a 429 asks for (when that wait is short enough). Each send builds its own
    // request, since a request message cannot be sent twice.
    private async Task<HttpResponseMessage> SendWithRetryAsync(Func<HttpRequestMessage> request, CancellationToken ct)
    {
        var response = await _http.SendAsync(request(), ct);
        if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;

        var wait = await RetryAfterAsync(response, ct);
        if (wait > MaxRetryDelay) return response;
        response.Dispose();
        await _delay(wait, ct);
        return await _http.SendAsync(request(), ct);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, object? body, string token)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: WriteJson);
        return request;
    }

    /// <summary>The wait a 429 asks for: the body's <c>retry_after</c> (seconds, may have decimals), else the header.</summary>
    internal static async Task<TimeSpan> RetryAfterAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.TryGetProperty("retry_after", out var field)
                && field.TryGetDouble(out var seconds) && seconds >= 0)
                // Anything past the cap is never waited for, so a huge value only has to stay above it.
                return TimeSpan.FromSeconds(Math.Min(seconds, LongestWaitSeconds));
        }
        catch (JsonException)
        {
            // No JSON body: fall back to the header.
        }
        if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
        return DefaultRetryDelay;
    }

    // A write (a message create or delete, #305) has two more plain answers: a 400 means Discord refused the payload,
    // and a 429 still there after the one retry says so. A read keeps #304's wording.
    private static DiscordResult<T> Map<T>(HttpResponseMessage response, string what, bool write) where T : class
    {
        var code = (int)response.StatusCode;
        return response.StatusCode switch
        {
            HttpStatusCode.BadRequest when write => DiscordResult<T>.Failed(DiscordFailure.BadPayload,
                $"Discord refused the {what} as invalid (HTTP 400). Nothing was posted for it."),
            HttpStatusCode.TooManyRequests when write => DiscordResult<T>.Failed(DiscordFailure.RateLimited,
                $"Discord is rate limiting the bot (429) even after one retry{WaitText(response)}. Try again later."),
            HttpStatusCode.Forbidden when write => DiscordResult<T>.Failed(DiscordFailure.MissingAccess,
                $"The bot may not post the {what} (403). Give it View Channel, Send Messages and Send Polls in that channel."),
            HttpStatusCode.NotFound when write => DiscordResult<T>.Failed(DiscordFailure.NotFound,
                $"Discord found nothing for the {what} (404): the channel or message does not exist, or the bot cannot see it."),
            HttpStatusCode.Unauthorized => DiscordResult<T>.Failed(DiscordFailure.TokenRejected,
                "Discord rejected the bot token (401). Paste the current token from the Developer Portal."),
            HttpStatusCode.Forbidden => DiscordResult<T>.Failed(DiscordFailure.MissingAccess,
                $"The bot has no access to the {what} (403). Invite it to the server and give it access."),
            HttpStatusCode.NotFound => DiscordResult<T>.Failed(DiscordFailure.NotFound,
                $"Discord found no {what} with that id (404). Check the id."),
            HttpStatusCode.TooManyRequests => DiscordResult<T>.Failed(DiscordFailure.RateLimited,
                $"Discord is rate limiting the bot (429){WaitText(response)}. Try again later."),
            _ when code >= 500 => DiscordResult<T>.Failed(DiscordFailure.Transient,
                $"Discord had a problem (HTTP {code}). Try again shortly."),
            _ => DiscordResult<T>.Failed(DiscordFailure.Unexpected, $"Discord refused the request for the {what} (HTTP {code})."),
        };
    }

    private static string WaitText(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delta ? $" and asks to wait {Math.Ceiling(delta.TotalSeconds):0} seconds" : string.Empty;
}
