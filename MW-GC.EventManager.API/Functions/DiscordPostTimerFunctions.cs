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
/// unless Automation is on and a token and both channels are saved. An Event is due when it has no
/// <c>DiscordPosts</c> row, has at least one Selection, and starts between <see cref="DiscordPostRules.MinimumLeadHours"/>
/// hours and <see cref="DiscordPostRules.AutomationWindowDays"/> days from now. At most
/// <see cref="DiscordPostRules.AutomationMaxPerRun"/> are posted per run, soonest first, so a backlog cannot flood the
/// channel. Every skipped or failed post is logged with the Event id and the reason, never with token text.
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
    internal async Task<int> RunOnceAsync(CancellationToken ct)
    {
        try
        {
            if (await WhyNotAsync(ct) is { } reason)
            {
                logger.LogInformation("Discord Automation did nothing: {Reason}", reason);
                return 0;
            }

            var now = Clock.GetUtcNow();
            // The Events first, then the posts: an Event posted by the button between the two reads has its row in the
            // second read and is skipped. Either way the post's claim stops a double post.
            var all = await events.GetAllAsync(ct);
            var posted = (await posts.GetAllAsync(ct)).Select(p => p.Id).ToHashSet();
            var due = new List<EventEntity>();
            foreach (var e in all.Where(e => !posted.Contains(e.Id)))
            {
                var lead = e.Date - now;
                if (lead <= TimeSpan.Zero) continue;
                if (lead > AutomationWindow) continue;
                if (lead < MinimumLead)
                    logger.LogInformation("Discord Automation skipped Event {EventId}: it starts in under {Hours} hours.", e.Id, DiscordPostRules.MinimumLeadHours);
                else if (e.Selections.Count == 0)
                    logger.LogInformation("Discord Automation skipped Event {EventId}: its Selections are not rolled yet.", e.Id);
                else
                    due.Add(e);
            }

            var count = 0;
            foreach (var e in due.OrderBy(e => e.Date).Take(DiscordPostRules.AutomationMaxPerRun))
            {
                var outcome = await service.PostAsync(e.Id, replace: false, ct);
                if (outcome.Result == DiscordPostResult.Posted) count++;
                else logger.LogWarning("Discord Automation did not post Event {EventId} ({Result}): {Message}", e.Id, outcome.Result, outcome.Message);
            }
            if (due.Count > DiscordPostRules.AutomationMaxPerRun)
                logger.LogInformation("Discord Automation posted {Max} Events this run; {Left} more wait for the next runs.",
                    DiscordPostRules.AutomationMaxPerRun, due.Count - DiscordPostRules.AutomationMaxPerRun);
            return count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The exception's text is left out on purpose: a token store's exception may carry the token.
            logger.LogError("Discord Automation failed ({ExceptionType}).", ex.GetType().Name);
            return 0;
        }
    }

    // Why this run does nothing, or null when it may post.
    private async Task<string?> WhyNotAsync(CancellationToken ct)
    {
        var row = await settings.GetAsync(ct);
        if (row is not { AutomationEnabled: true }) return "Automation is off.";
        if (!DiscordIds.IsSnowflake(row.AnnouncementChannelId) || !DiscordIds.IsSnowflake(row.PollChannelId))
            return "the announcement or poll channel is not saved.";
        if (!await tokens.IsSetAsync(ct)) return "no bot token is stored.";
        return null;
    }
}
