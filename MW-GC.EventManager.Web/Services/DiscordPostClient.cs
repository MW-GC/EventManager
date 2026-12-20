using System.Net;
using System.Net.Http.Json;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.Web.Services;

/// <summary>
/// An Event's Discord post on the API (#305): <c>GET api/events/{id}/discord-post</c> reads what is posted (404 when
/// nothing is) and <c>POST</c> posts the announcement and the vote, with <c>?replace=true</c> to post it anew. The API
/// answers every outcome with a <see cref="DiscordPost"/> carrying a plain message. No method throws for an API failure.
/// </summary>
public sealed class DiscordPostClient(HttpClient http)
{
    public async Task<DiscordPostResult> GetAsync(Guid eventId)
    {
        try
        {
            using var response = await http.GetAsync(Path(eventId));
            if (response.StatusCode == HttpStatusCode.NotFound) return DiscordPostResult.NotPosted.Instance;
            return await ReadAsync(response);
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return new DiscordPostResult.Failed(null, ApiResult.FromException(ex));
        }
    }

    /// <summary>Posts the Event; <paramref name="replace"/> deletes the bot's old messages and posts anew.</summary>
    public async Task<DiscordPostResult> PostAsync(Guid eventId, bool replace)
    {
        try
        {
            using var response = await http.PostAsync(Path(eventId) + (replace ? "?replace=true" : string.Empty), null);
            return await ReadAsync(response);
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return new DiscordPostResult.Failed(null, ApiResult.FromException(ex));
        }
    }

    /// <summary>
    /// Closes the vote and picks the winner (#306): <c>POST api/events/{id}/discord-post/close</c>. A 409 (closed
    /// before, or Discord still counting) is <see cref="DiscordPostResult.Conflict"/> with what is stored.
    /// </summary>
    public async Task<DiscordPostResult> CloseVoteAsync(Guid eventId)
    {
        try
        {
            using var response = await http.PostAsync(Path(eventId) + "/close", null);
            return await ReadAsync(response);
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return new DiscordPostResult.Failed(null, ApiResult.FromException(ex));
        }
    }

    private static string Path(Guid eventId) => $"api/events/{eventId}/discord-post";

    private static async Task<DiscordPostResult> ReadAsync(HttpResponseMessage response)
    {
        // A session that expired answers with the sign-in page, not the API's JSON.
        if (response.IsSuccessStatusCode && await ApiResult.ErrorAsync(response) is { } expired)
            return new DiscordPostResult.Failed(null, expired);
        var post = await TryReadAsync(response);
        if (response.IsSuccessStatusCode)
            return post is null ? new DiscordPostResult.Failed(null, ApiResult.UnreadableMessage) : new DiscordPostResult.Stored(post);
        if (response.StatusCode == HttpStatusCode.Conflict && post is not null) return new DiscordPostResult.Conflict(post);
        // 422 (nothing may be posted), 502 (Discord refused) and 404 (no such Event) carry the API's message.
        if (post is { Message.Length: > 0 }) return new DiscordPostResult.Failed(post, post.Message);
        return new DiscordPostResult.Failed(null, ApiResult.ForStatus(response.StatusCode));
    }

    private static async Task<DiscordPost?> TryReadAsync(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        try
        {
            return await response.Content.ReadFromJsonAsync<DiscordPost>();
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return null;
        }
    }
}

/// <summary>A read or post of an Event's Discord post: exactly one of the outcomes below.</summary>
public abstract record DiscordPostResult
{
    private DiscordPostResult() { }

    /// <summary>What is posted now (whole, or with a part still missing).</summary>
    public sealed record Stored(DiscordPost Post) : DiscordPostResult;

    /// <summary>Nothing of the Event is posted.</summary>
    public sealed record NotPosted : DiscordPostResult
    {
        public static readonly NotPosted Instance = new();
    }

    /// <summary>409: already posted, or another post of it is running; <see cref="Post"/> is what is stored.</summary>
    public sealed record Conflict(DiscordPost Post) : DiscordPostResult;

    /// <summary>The request failed; the message says why. <see cref="Post"/> is what is still posted, when the API said.</summary>
    public sealed record Failed(DiscordPost? Post, string Error) : DiscordPostResult;
}
