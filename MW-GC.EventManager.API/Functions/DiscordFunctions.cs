using Azure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.API.Validation;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Functions;

/// <summary>
/// The Discord settings, the bot token and the connection check (#304). Admin only through the Static Web App's
/// <c>/api/*</c> rule, like every other route. The token is write-only: no route returns it, and a failure on any of
/// these routes is logged without the exception's text, so a store that echoes the token cannot put it in a log line.
/// </summary>
internal sealed class DiscordFunctions(
    DiscordSettingsStore settings,
    IBotTokenStore tokens,
    DiscordConnectionCheck check,
    ILogger<DiscordFunctions> logger)
{
    /// <summary>The token route's body: <c>{"token": "..."}</c>.</summary>
    internal sealed record TokenBody(string? Token);

    /// <summary>
    /// The settings and whether a token is stored, never the token. No row yet reads as the defaults (Automation
    /// off) with no ETag header; a stored row's ETag is in the ETag header.
    /// </summary>
    [Function("GetDiscordSettings")]
    public Task<IActionResult> GetSettings(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "discord/settings")] HttpRequest req,
        CancellationToken ct) => RunAsync("GetDiscordSettings", ct, async () =>
    {
        var row = await settings.GetAsync(ct);
        return Settings(req, row ?? new DiscordSettingsEntity(), row?.ETag ?? default, await TokenStatusAsync(ct));
    });

    /// <summary>
    /// Saves the ids and the Automation switch, by the repo's conditional-write rule (as Event metrics do): no
    /// If-Match only creates the row (a stored row is a 409); an If-Match replaces it while the tag still matches
    /// (a stale tag, or any tag when no row is stored, is a 409). A <c>tokenStatus</c> in the body is ignored.
    /// </summary>
    [Function("PutDiscordSettings")]
    public Task<IActionResult> PutSettings(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "discord/settings")] HttpRequest req,
        CancellationToken ct) => RunAsync("PutDiscordSettings", ct, async () =>
    {
        var body = await RequestBody.ReadAsync<DiscordSettings>(req, ct);
        if (!body.Ok) return body.Error;
        if (body.Value.Validate() is [var first, ..]) return new BadRequestObjectResult(first.Message);

        var row = DiscordSettingsEntity.From(body.Value);
        var ifMatch = EntityResults.IfMatch(req);
        if (ifMatch == default)
        {
            if (!await settings.TryAddAsync(row, ct)) return EntityResults.Conflict();
        }
        else if (await settings.UpdateAsync(row, ifMatch, ct) != UpdateOutcome.Updated)
        {
            return EntityResults.Conflict();
        }
        return Settings(req, row, row.ETag, await TokenStatusAsync(ct));
    });

    /// <summary>Stores the bot token (<c>{"token": "..."}</c>) and answers 204 with no body. The token is never echoed.</summary>
    [Function("PutDiscordToken")]
    public Task<IActionResult> PutToken(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "discord/token")] HttpRequest req,
        CancellationToken ct) => RunAsync("PutDiscordToken", ct, async () =>
    {
        var body = await RequestBody.ReadAsync<TokenBody>(req, ct);
        if (!body.Ok) return body.Error;
        if (BotToken.Message(body.Value.Token) is { } error) return new BadRequestObjectResult(error);

        await tokens.SetAsync(body.Value.Token!.Trim(), ct);
        return new NoContentResult();
    });

    /// <summary>Removes the bot token. 204 whether or not one was stored.</summary>
    [Function("DeleteDiscordToken")]
    public Task<IActionResult> DeleteToken(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "discord/token")] HttpRequest req,
        CancellationToken ct) => RunAsync("DeleteDiscordToken", ct, async () =>
    {
        await tokens.ClearAsync(ct);
        return new NoContentResult();
    });

    /// <summary>Runs the connection check against the SAVED settings and answers its steps in order.</summary>
    [Function("CheckDiscordConnection")]
    public Task<IActionResult> Check(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "discord/check")] HttpRequest req,
        CancellationToken ct) => RunAsync("CheckDiscordConnection", ct, async () =>
    {
        var row = await settings.GetAsync(ct) ?? new DiscordSettingsEntity();
        // The status passed here is not read: the check asks the token store itself, as its first step.
        return new OkObjectResult(await check.RunAsync(row.ToSettings(DiscordTokenStatus.NotSet), ct));
    });

    private async Task<DiscordTokenStatus> TokenStatusAsync(CancellationToken ct) =>
        await tokens.IsSetAsync(ct) ? DiscordTokenStatus.Set : DiscordTokenStatus.NotSet;

    private static OkObjectResult Settings(HttpRequest req, DiscordSettingsEntity row, ETag eTag, DiscordTokenStatus status)
    {
        if (eTag != default) req.HttpContext.Response.Headers[HeaderNames.ETag] = eTag.ToString();
        return new OkObjectResult(row.ToSettings(status));
    }

    /// <summary>
    /// <see cref="RouteFailures.RunAsync"/>'s status codes and bodies, but the log line names only the exception's
    /// type and storage status, never its message: a token store's exception may carry the token.
    /// </summary>
    private async Task<IActionResult> RunAsync(string operation, CancellationToken ct, Func<Task<IActionResult>> route)
    {
        try
        {
            return await route();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var outage = RouteFailures.IsOutage(ex);
            logger.LogError("{Operation} failed ({ExceptionType}, status {Status}).",
                operation, ex.GetType().Name, (ex as RequestFailedException)?.Status);
            return outage
                ? new ObjectResult(RouteFailures.UnavailableMessage) { StatusCode = StatusCodes.Status503ServiceUnavailable }
                : new ObjectResult(RouteFailures.UnexpectedMessage) { StatusCode = StatusCodes.Status500InternalServerError };
        }
    }
}
