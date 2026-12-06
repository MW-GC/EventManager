using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Services;

namespace MW_GC.EventManager.API.Functions;

/// <summary>
/// The daily Series run (#204, ADR 0002): a timer trigger with no HTTP surface, so the anonymous HTTP
/// triggers and the Static Web App link are unchanged. All the work is in <see cref="SeriesExtender"/>.
/// </summary>
internal sealed class SeriesTimerFunctions(SeriesExtender extender, ILogger<SeriesTimerFunctions> logger)
{
    /// <summary>
    /// NCRONTAB (second, minute, hour, day, month, day of week): every day at 04:00. The host reads it in UTC,
    /// since the app sets no <c>WEBSITE_TIME_ZONE</c>.
    /// </summary>
    public const string Schedule = "0 0 4 * * *";

    /// <summary>Logged at Information when the host runs a missed 04:00 run late (it was not running then).</summary>
    public const string PastDueMessage = "ExtendSeries timer run is past due (the host was not running at the scheduled time); running once now.";

    /// <summary>The clock the run reads "now" from. Tests set a fixed one.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>
    /// Extends every Series. Not run when the host starts: a run on every restart or scale-out would add
    /// nothing the daily run does not, and a new Series generates its own Occurrences when it is created. A
    /// host that was down at 04:00 runs the missed one once when it starts (past due); that run is logged as
    /// such, so it is not mistaken for a run on start.
    /// </summary>
    [Function("ExtendSeries")]
    public Task Run([TimerTrigger(Schedule, RunOnStartup = false)] TimerInfo timer, CancellationToken ct)
    {
        if (timer.IsPastDue) logger.LogInformation(PastDueMessage);
        return extender.ExtendAllAsync(Clock, ct);
    }
}
