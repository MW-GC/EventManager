using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.API.Validation;
using MW_GC.EventManager.Shared.Entities;

namespace MW_GC.EventManager.API.Functions;

internal sealed class EventFunctions
{
    private readonly TableStore<EventEntity> _store;
    private readonly TableStore<GameEntity> _games;
    private readonly TableStore<ActivityEntity> _activities;
    private readonly TableStore<EventMetricsEntity> _metrics;
    private readonly TableStore<SeriesEntity> _series;
    private readonly TableStore<DiscordPostEntity> _discordPosts;
    private readonly ILogger<EventFunctions> _logger;

    /// <param name="metrics">The Event metrics table; deleting an Event deletes its row there too.</param>
    /// <param name="series">
    /// The Series table (#204): deleting an Occurrence records its key there as cancelled, so the generator
    /// never makes it again. Required, so a host without it fails to start instead of losing cancels.
    /// </param>
    /// <param name="discordPosts">The Discord posts table (#305); deleting an Event deletes its row there too.</param>
    public EventFunctions(
        TableStore<EventEntity> store,
        TableStore<GameEntity> games,
        TableStore<ActivityEntity> activities,
        TableStore<EventMetricsEntity> metrics,
        TableStore<SeriesEntity> series,
        TableStore<DiscordPostEntity> discordPosts,
        ILogger<EventFunctions> logger)
    {
        _store = store;
        _games = games;
        _activities = activities;
        _metrics = metrics;
        _series = series;
        _discordPosts = discordPosts;
        _logger = logger;
    }

    [Function("GetEvents")]
    public Task<IActionResult> GetAll(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "events")] HttpRequest req,
        CancellationToken ct) => RouteFailures.RunAsync(_logger, "GetEvents", ct, async () =>
    {
        var events = await _store.GetAllAsync(ct);
        return new OkObjectResult(events);
    });

    [Function("GetEvent")]
    public Task<IActionResult> Get(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "events/{id:guid}")] HttpRequest req,
        Guid id, CancellationToken ct) => RouteFailures.RunAsync(_logger, "GetEvent", ct, async () =>
    {
        var evt = await _store.GetAsync(id, ct);
        return evt is null ? new NotFoundResult() : EntityResults.Ok(req, evt);
    });

    [Function("SaveCustomizedEvent")]
    public Task<IActionResult> SaveCustomized(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "events")] HttpRequest req,
        CancellationToken ct) => RouteFailures.RunAsync(_logger, "SaveCustomizedEvent", ct, async () =>
    {
        var body = await RequestBody.ReadAsync<EventEntity>(req, ct);
        if (!body.Ok) return body.Error;
        var entity = body.Value;
        // A create is always a standalone Event: Occurrences are made by their Series, so the Occurrence
        // fields in a body are ignored (and a body cannot claim one to send zero Selections).
        entity.SeriesId = null;
        entity.OccurrenceKey = null;
        entity.Modified = false;
        if (EventValidator.Validate(entity) is { } error) return new BadRequestObjectResult(error);

        var createId = Guid.NewGuid();
        if (IdempotencyKey.IsSent(req) && !IdempotencyKey.TryRead(req, out createId))
            return new BadRequestObjectResult(IdempotencyKey.Message);

        entity.Id = createId;
        entity.NormalizeWinner();
        // Older clients still get a fresh ID; all creates use atomic inserts.
        if (!await _store.TryAddAsync(entity, ct))
        {
            var existing = await _store.GetAsync(createId, ct);
            if (existing is not null && CreateDetails(existing) == CreateDetails(entity))
                return EntityResults.Ok(req, existing);
            return new ConflictObjectResult("This create key already exists with different details. Reload the event list and edit the saved event; do not start another create to retry this save.");
        }
        return EntityResults.Created(req, $"/api/events/{entity.Id}", entity);
    });

    // Compare normalized domain data, not row keys, timestamps or ETags. Never overwrite
    // a later edit when reconciling an ambiguous create response.
    private static string CreateDetails(EventEntity entity) => System.Text.Json.JsonSerializer.Serialize(new
    {
        entity.Name, Date = entity.Date.ToUniversalTime(), entity.Selections, entity.UniqueGamesOnly, entity.WinnerActivityId
    });

    [Function("UpdateEvent")]
    public Task<IActionResult> Update(
        [HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "events/{id:guid}")] HttpRequest req,
        Guid id, CancellationToken ct) => RouteFailures.RunAsync(_logger, "UpdateEvent", ct, async () =>
    {
        var existing = await _store.GetAsync(id, ct);
        if (existing is null) return new NotFoundResult();

        var body = await RequestBody.ReadAsync<EventEntity>(req, ct);
        if (!body.Ok) return body.Error;
        var entity = body.Value;
        // The Occurrence fields come from the stored row, never the body. Editing an Occurrence by hand
        // (the "this occurrence" scope) marks it Modified, so no Series edit rewrites it afterwards.
        entity.SeriesId = existing.SeriesId;
        entity.OccurrenceKey = existing.OccurrenceKey;
        entity.Modified = existing.SeriesId is not null;
        if (EventValidator.Validate(entity) is { } error) return new BadRequestObjectResult(error);

        entity.Id = id;
        entity.NormalizeWinner();
        return await EntityResults.UpdateAsync(_store, req, entity, ct);
    });

    [Function("DeleteEvent")]
    public Task<IActionResult> Delete(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "events/{id:guid}")] HttpRequest req,
        Guid id, CancellationToken ct) => RouteFailures.RunAsync(_logger, "DeleteEvent", ct, async () =>
    {
        // Cancelling one Occurrence: its key is recorded on its Series first, so the generator never makes
        // it again, even after a rule edit that still produces it. A stale If-Match records nothing.
        if (await _store.GetAsync(id, ct) is { SeriesId: { } seriesId, OccurrenceKey: { } key } occurrence)
        {
            var ifMatch = EntityResults.IfMatch(req);
            if (ifMatch != default && ifMatch != Azure.ETag.All && ifMatch != occurrence.ETag) return EntityResults.Conflict();
            await SeriesOccurrences.RecordSkippedAsync(_series, seriesId, [key], ct);
        }

        var result = await EntityResults.DeleteAsync(_store, req, id, ct);
        // The Event's metrics row and Discord post row go with it (ADR 0001). A 204 also covers an
        // Event that was already gone, so a retried delete removes a row an interrupted one left
        // behind; a 409 (stale If-Match) deleted nothing, so both rows stay too. The Discord messages
        // themselves are not deleted (#305).
        if (result is NoContentResult)
        {
            await _metrics.DeleteAsync(id, ct: ct);
            await _discordPosts.DeleteAsync(id, ct: ct);
        }
        return result;
    });
}
