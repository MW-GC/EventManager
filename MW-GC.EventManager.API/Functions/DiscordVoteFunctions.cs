using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Validation;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Functions;

/// <summary>
/// Close the vote and pick the winner (#306), the button on the Event's details. Admin only through the Static Web
/// App's <c>/api/*</c> rule, like every other route. Every answer's body is a <see cref="DiscordPost"/> with the stored
/// result and a plain <see cref="DiscordPost.Message"/>; a failure is logged without exception text.
/// </summary>
internal sealed class DiscordVoteFunctions(DiscordVoteService service, ILogger<DiscordVoteFunctions> logger)
{
    /// <summary>
    /// Ends the Event's poll if it still runs, reads the final count and sets the Winner. 200 when closed; 409 when it
    /// was closed before (with the stored result, no Discord call), or Discord is still counting, or another close is
    /// running; 404 for no Event or nothing posted; 422 when there is nothing to close (no token, no poll, or a Winner
    /// already); 502 when Discord refused or could not be reached (what was done before is kept, and in the body).
    /// </summary>
    [Function("CloseDiscordVote")]
    public Task<IActionResult> Close(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "events/{id:guid}/discord-post/close")] HttpRequest req,
        Guid id, CancellationToken ct) => RouteFailures.RunWithoutExceptionTextAsync(logger, "CloseDiscordVote", ct, async () =>
    {
        var outcome = await service.CloseAsync(id, endEarly: true, ct);
        var body = outcome.Post ?? new DiscordPost { EventId = id, Message = outcome.Message };
        var status = outcome.Result switch
        {
            DiscordCloseResult.Closed => StatusCodes.Status200OK,
            DiscordCloseResult.NotFound => StatusCodes.Status404NotFound,
            DiscordCloseResult.Refused => StatusCodes.Status422UnprocessableEntity,
            DiscordCloseResult.Failed => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status409Conflict,
        };
        return new ObjectResult(body) { StatusCode = status };
    });
}
