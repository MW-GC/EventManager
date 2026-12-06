using System.Net;
using System.Net.Http.Json;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.Web.Services;

/// <summary>
/// The Discord settings on the API (#304): <c>GET</c> and <c>PUT api/discord/settings</c>, <c>PUT</c> and
/// <c>DELETE api/discord/token</c>, and <c>POST api/discord/check</c>. The settings row's version travels in the ETag
/// header, as Event metrics do: a read returns it (none before the first save), and a save sends it back as If-Match,
/// or sends none when there was no row, which only creates one. The token is sent once and never read back. No
/// method throws for an API failure: each returns a result that says what happened.
/// </summary>
public sealed class DiscordSettingsClient(HttpClient http)
{
    public async Task<DiscordSettingsResult> GetAsync()
    {
        try
        {
            using var response = await http.GetAsync("api/discord/settings");
            return await ReadAsync(response);
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return new DiscordSettingsResult.Failed(ApiResult.FromException(ex));
        }
    }

    /// <summary>Saves the ids and the Automation switch. <paramref name="eTag"/> is the tag last read or saved.</summary>
    public async Task<DiscordSettingsResult> SaveAsync(DiscordSettings settings, string? eTag)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, "api/discord/settings") { Content = JsonContent.Create(settings) };
            // Azure's weak tags (W/"datetime'...'") are sent as read, without .NET's header parsing.
            if (eTag is not null) request.Headers.TryAddWithoutValidation("If-Match", eTag);
            using var response = await http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Conflict) return DiscordSettingsResult.Stale.Instance;
            return await ReadAsync(response);
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return new DiscordSettingsResult.Failed(ApiResult.FromException(ex));
        }
    }

    /// <summary>Stores the bot token. Null on success, otherwise the message.</summary>
    public Task<string?> SaveTokenAsync(string token) =>
        ApiResult.SendAsync(() => http.PutAsJsonAsync("api/discord/token", new { token }));

    /// <summary>Removes the bot token. Null on success, otherwise the message.</summary>
    public Task<string?> ClearTokenAsync() => ApiResult.SendAsync(() => http.DeleteAsync("api/discord/token"));

    /// <summary>Runs the connection check on the saved settings: its steps, or the failure message.</summary>
    public async Task<(List<DiscordCheckStep>? Steps, string? Error)> CheckAsync()
    {
        try
        {
            using var response = await http.PostAsync("api/discord/check", null);
            if (await ApiResult.ErrorAsync(response) is { } error) return (null, error);
            return await response.Content.ReadFromJsonAsync<List<DiscordCheckStep>>() is { } steps
                ? (steps, null)
                : (null, ApiResult.UnreadableMessage);
        }
        catch (Exception ex) when (ApiResult.IsApiFailure(ex))
        {
            return (null, ApiResult.FromException(ex));
        }
    }

    private static async Task<DiscordSettingsResult> ReadAsync(HttpResponseMessage response)
    {
        if (await ApiResult.ErrorAsync(response) is { } error) return new DiscordSettingsResult.Failed(error);
        if (await response.Content.ReadFromJsonAsync<DiscordSettings>() is not { } settings)
            return new DiscordSettingsResult.Failed(ApiResult.UnreadableMessage);
        var eTag = response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null;
        return new DiscordSettingsResult.Stored(settings, string.IsNullOrEmpty(eTag) ? null : eTag);
    }
}

/// <summary>A read or save of the Discord settings: exactly one of the three outcomes below.</summary>
public abstract record DiscordSettingsResult
{
    private DiscordSettingsResult() { }

    /// <summary>The settings as stored, with the row's ETag (null before the first save).</summary>
    public sealed record Stored(DiscordSettings Settings, string? ETag) : DiscordSettingsResult;

    /// <summary>The request failed; the message says why.</summary>
    public sealed record Failed(string Error) : DiscordSettingsResult;

    /// <summary>Someone else saved first (409): the tag sent was stale, or a first save lost the race.</summary>
    public sealed record Stale : DiscordSettingsResult
    {
        public static readonly Stale Instance = new();
    }
}
