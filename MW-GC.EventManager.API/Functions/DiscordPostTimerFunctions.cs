using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Functions;

/// <summary>
/// Automation (#305): every 15 minutes, posts the Events that are due through the same
/// <see cref="DiscordPostService.PostAsync"/> the button calls. A timer trigger with no HTTP surface. It does nothing
/// unless Automation is on and a token and both channels are saved. An Event is due when it has at least one Selection,
/// starts between <see cref="DiscordPostRules.MinimumLeadHours"/> hours and
/// <see cref="DiscordPostRules.AutomationWindowDays"/> days from now, and either has no <c>DiscordPosts</c> row or has
/// an incomplete one (<c>PostedAt</c> null) that nobody holds (no claim, or one older than
/// <see cref="DiscordPostService.StaleClaimAge"/>). Such a retry posts only what is missing, every run while the Event
/// is in the window: there is no attempt counter and no back-off. A finished row is never touched. At most
/// <see cref="DiscordPostRules.AutomationMaxPerRun"/> are posted per run, Events with no row first, then retries, each
/// soonest first, so a backlog cannot flood the channel. Every skipped or failed post is logged with the Event id and
/// the reason, never with token text.
/// </summary>
internal sealed class DiscordPostTimerFunctions(
    DiscordSettingsStore settings,
    IBotTokenStore tokens,
    TableStore<EventEntity> events,
    TableStore<DiscordPostEntity> posts,
    DiscordPostService service,
    ILogger<DiscordPostTimerFunctions> logger)
{
    /// <summary>NCRONTAB (second, minute, hour, day, month, day of week): every 15 minutes, read in UTC like the Series timer.</summary>
    public const string Schedule = "0 */15 * * * *";

    /// <summary>How far ahead Automation posts an Event (Nerd's call; the Settings page states it).</summary>
    public static readonly TimeSpan AutomationWindow = TimeSpan.FromDays(DiscordPostRules.AutomationWindowDays);

    /// <summary>The nearest an Event may be for Automation: the vote's close plus Discord's shortest poll.</summary>
    public static readonly TimeSpan MinimumLead = TimeSpan.FromHours(DiscordPostRules.MinimumLeadHours);

    /// <summary>The clock the run reads "now" from. Tests set a fixed one.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    [Function("PostDueEventsToDiscord")]
    public Task Run([TimerTrigger(Schedule, RunOnStartup = false)] TimerInfo timer, CancellationToken ct) => RunOnceAsync(ct);

    /// <summary>One run; returns how many Events it posted.</summary>
    internal Task<int> RunOnceAsync(CancellationToken ct) => DiscordTimerRun.GuardedAsync(logger, "Discord Automation", ct, async () =>
    {
        if (await DiscordTimerRun.WhyNotAsync(settings, tokens, row => row.AutomationEnabled, "Automation is off.", ct) is { } reason)
        {
            logger.LogInformation("Discord Automation did nothing: {Reason}", reason);
            return 0;
        }

        var now = Clock.GetUtcNow();
        // The Events first, then the posts: an Event posted by the button between the two reads has its row in the
        // second read and is skipped. Either way the post's claim stops a double post.
        var all = await events.GetAllAsync(ct);
        var rows = (await posts.GetAllAsync(ct)).ToDictionary(p => p.Id);
        var due = new List<(EventEntity Event, bool Retry)>();
        foreach (var e in all)
        {
            var row = rows.GetValueOrDefault(e.Id);
            // A finished post is never touched; a claimed one has a caller working on it right now.
            if (row is not null && (row.PostedAt is not null || IsClaimed(row, now))) continue;
            var lead = e.Date - now;
            if (lead <= TimeSpan.Zero) continue;
            if (lead > AutomationWindow) continue;
            if (lead < MinimumLead)
                logger.LogInformation("Discord Automation skipped Event {EventId}: it starts in under {Hours} hours.", e.Id, DiscordPostRules.MinimumLeadHours);
            else if (e.Selections.Count == 0)
                logger.LogInformation("Discord Automation skipped Event {EventId}: its Selections are not rolled yet.", e.Id);
            else
                due.Add((e, row is not null));
        }

        var count = 0;
        // Events never tried come before retries of incomplete posts, each group soonest first: a retry has no
        // attempt counter or back-off, so without this five Events that keep failing would fill every run and
        // starve a fresh Event of its post.
        var batch = due.OrderBy(d => d.Retry).ThenBy(d => d.Event.Date).Take(DiscordPostRules.AutomationMaxPerRun).Select(d => d.Event);
        foreach (var e in batch)
        {
            var outcome = await service.PostAsync(e.Id, replace: false, ct);
            if (outcome.Result == DiscordPostResult.Posted) count++;
            else logger.LogWarning("Discord Automation did not post Event {EventId} ({Result}): {Message}", e.Id, outcome.Result, outcome.Message);
        }
        if (due.Count > DiscordPostRules.AutomationMaxPerRun)
            logger.LogInformation("Discord Automation posted {Max} Events this run; {Left} more wait for the next runs.",
                DiscordPostRules.AutomationMaxPerRun, due.Count - DiscordPostRules.AutomationMaxPerRun);
        return count;
    });

    // The service's own rule: a claim younger than StaleClaimAge belongs to a caller still posting.
    private static bool IsClaimed(DiscordPostEntity row, DateTimeOffset now) =>
        row.ClaimedAt is { } at && now - at < DiscordPostService.StaleClaimAge;
}

/// <summary>What the two Discord timers (posting #305, closing votes #306) share: the run guard and the settings check.</summary>
internal static class DiscordTimerRun
{
    /// <summary>
    /// Runs one timer pass. A failure ends it with one Error line naming only the exception's type (a token store's
    /// exception may carry the token), and the pass counts 0.
    /// </summary>
    public static async Task<int> GuardedAsync(ILogger logger, string what, CancellationToken ct, Func<Task<int>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The exception's text is left out on purpose: a token store's exception may carry the token.
            logger.LogError("{What} failed ({ExceptionType}).", what, ex.GetType().Name);
            return 0;
        }
    }

    /// <summary>Why a pass does nothing (its switch off, a channel not saved, no token), or null when it may run.</summary>
    public static async Task<string?> WhyNotAsync(DiscordSettingsStore settings, IBotTokenStore tokens, Func<DiscordSettingsEntity, bool> enabled,
        string off, CancellationToken ct)
    {
        var row = await settings.GetAsync(ct);
        if (row is null || !enabled(row)) return off;
        if (!DiscordIds.IsSnowflake(row.AnnouncementChannelId) || !DiscordIds.IsSnowflake(row.PollChannelId))
            return "the announcement or poll channel is not saved.";
        if (!await tokens.IsSetAsync(ct)) return "no bot token is stored.";
        return null;
    }
}
