using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.API.Validation;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Functions;

/// <summary>
/// An Event's Discord post (#305): read it, and post it (the button on the Event's details). Admin only through the
/// Static Web App's <c>/api/*</c> rule, like every other route. Every answer's body is a <see cref="DiscordPost"/> with a
/// plain <see cref="DiscordPost.Message"/>; a failure is logged without exception text (a token store's exception may
/// carry the token).
/// </summary>
internal sealed class DiscordPostFunctions(
    TableStore<DiscordPostEntity> posts,
    DiscordPostService service,
    ILogger<DiscordPostFunctions> logger)
{
    /// <summary>The stored post of the Event: 200 with it, or 404 when nothing of it is posted.</summary>
    [Function("GetDiscordPost")]
    public Task<IActionResult> Get(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "events/{id:guid}/discord-post")] HttpRequest req,
        Guid id, CancellationToken ct) => RouteFailures.RunWithoutExceptionTextAsync(logger, "GetDiscordPost", ct, async () =>
    {
        var row = await posts.GetAsync(id, ct);
        return row is null || !row.HasAnyMessage()
            ? new NotFoundObjectResult(new DiscordPost { EventId = id, Message = "Not posted to Discord yet." })
            : new OkObjectResult(row.ToPost(DiscordPostService.Describe(row)));
    });

    /// <summary>
    /// Posts the Event: the announcement and the vote. 200 when posted; 409 when it already is (or another post of it
    /// is running), with what is stored; <c>?replace=true</c> deletes the bot's old messages and posts anew. 422 when
    /// nothing may be posted (no token or channels, the Event too close or too far), 404 for no such Event, and 502
    /// when Discord refused or could not be reached (what was posted before that is kept, and in the body).
    /// </summary>
    [Function("PostDiscordPost")]
    public Task<IActionResult> Post(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "events/{id:guid}/discord-post")] HttpRequest req,
        Guid id, CancellationToken ct) => RouteFailures.RunWithoutExceptionTextAsync(logger, "PostDiscordPost", ct, async () =>
    {
        var replace = string.Equals(req.Query["replace"], "true", StringComparison.OrdinalIgnoreCase);
        var outcome = await service.PostAsync(id, replace, ct);
        var body = outcome.Post ?? new DiscordPost { EventId = id, Message = outcome.Message };
        var status = outcome.Result switch
        {
            DiscordPostResult.Posted => StatusCodes.Status200OK,
            DiscordPostResult.AlreadyPosted or DiscordPostResult.InProgress => StatusCodes.Status409Conflict,
            DiscordPostResult.EventNotFound => StatusCodes.Status404NotFound,
            DiscordPostResult.Refused => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status502BadGateway,
        };
        return new ObjectResult(body) { StatusCode = status };
    });
}
