using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Discord;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Functions;

/// <summary>
/// Closing votes automatically (#306): every 15 minutes, in UTC like the post timer, closes every vote that is due
/// through the same <see cref="DiscordVoteService.CloseAsync"/> the button calls, but never ends a poll early: a poll
/// still running is skipped without a word and looked at again next run. It does nothing unless its own setting
/// (<see cref="DiscordSettingsEntity.CloseVoteAutomation"/>) is on and a token and both channels are saved. A vote is
/// due when its Event is not past, has no Winner chosen by hand, and its row is posted with a poll and not closed. At
/// most <see cref="DiscordPostRules.AutomationMaxPerRun"/> are closed per run, soonest Event first. A vote Discord is
/// still counting is tried again next run; a vote that ended with no votes is closed and never tried again. A failure
/// (one Event's only: the others still run) is logged as a Warning with the Event id, the result and the failure's
/// kind, never exception text or the token.
/// </summary>
internal sealed class DiscordVoteTimerFunctions(
    DiscordSettingsStore settings,
    IBotTokenStore tokens,
    TableStore<EventEntity> events,
    TableStore<DiscordPostEntity> posts,
    DiscordVoteService service,
    ILogger<DiscordVoteTimerFunctions> logger)
{
    private const string What = "Closing votes automatically";

    /// <summary>The clock the run reads "now" from. Tests set a fixed one.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    [Function("CloseDueDiscordVotes")]
    public Task Run([TimerTrigger(DiscordPostTimerFunctions.Schedule, RunOnStartup = false)] TimerInfo timer, CancellationToken ct) => RunOnceAsync(ct);

    /// <summary>One run; returns how many votes it closed.</summary>
    internal Task<int> RunOnceAsync(CancellationToken ct) => DiscordTimerRun.GuardedAsync(logger, What, ct, async () =>
    {
        if (await DiscordTimerRun.WhyNotAsync(settings, tokens, row => row.CloseVoteAutomation, "it is off.", ct) is { } reason)
        {
            logger.LogInformation("{What} did nothing: {Reason}", What, reason);
            return 0;
        }

        var now = Clock.GetUtcNow();
        // The rows first, then the Events: a row closed by the button between the two reads is closed in the service's
        // own read, which answers AlreadyClosed and sends nothing.
        var open = (await posts.GetAllAsync(ct)).Where(r => r.ClosedAt is null && r.PollMessageId.Length > 0 && r.PostedAt is not null)
            .ToDictionary(r => r.Id);
        // A Winner chosen by hand before anything was picked means the vote is not used: nothing to do, every run.
        var due = (await events.GetAllAsync(ct))
            .Where(e => open.TryGetValue(e.Id, out var row) && e.Date > now && (e.WinnerActivityId is null || row.PickedActivityId is not null))
            .OrderBy(e => e.Date).ToList();

        var count = 0;
        foreach (var e in due.Take(DiscordPostRules.AutomationMaxPerRun))
        {
            DiscordCloseOutcome outcome;
            try
            {
                outcome = await service.CloseAsync(e.Id, endEarly: false, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // One Event's storage failure does not stop the others. Its type only: never the exception's text.
                logger.LogWarning("{What} did not close the vote of Event {EventId} ({Result}, {Failure}).", What, e.Id, "Exception", ex.GetType().Name);
                continue;
            }
            switch (outcome.Result)
            {
                case DiscordCloseResult.Closed:
                    count++;
                    break;
                case DiscordCloseResult.NotEnded:
                    break;
                case DiscordCloseResult.TryAgain:
                    // Discord is still counting, or the Event changed meanwhile: the next run tries again.
                    logger.LogInformation("{What} will try the vote of Event {EventId} again next run: {Message}", What, e.Id, outcome.Message);
                    break;
                default:
                    logger.LogWarning("{What} did not close the vote of Event {EventId} ({Result}, {Failure}).",
                        What, e.Id, outcome.Result, outcome.Failure?.ToString() ?? "none");
                    break;
            }
        }
        if (due.Count > DiscordPostRules.AutomationMaxPerRun)
            logger.LogInformation("{What} closed {Max} votes this run; {Left} more wait for the next runs.",
                What, DiscordPostRules.AutomationMaxPerRun, due.Count - DiscordPostRules.AutomationMaxPerRun);
        return count;
    });
}
