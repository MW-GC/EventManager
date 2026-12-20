using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>How one post ended.</summary>
internal enum DiscordPostResult
{
    /// <summary>Every part the Event gets is posted now (200).</summary>
    Posted,

    /// <summary>The Event was already posted; nothing was sent (409).</summary>
    AlreadyPosted,

    /// <summary>Another caller is posting the Event right now; nothing was sent (409).</summary>
    InProgress,

    /// <summary>No Event with that id (404).</summary>
    EventNotFound,

    /// <summary>Refused before anything was sent or stored: no token, no channels, the Event too close or too far (422).</summary>
    Refused,

    /// <summary>Discord refused or could not be reached; what was posted before that is kept (502).</summary>
    Failed,
}

/// <summary>One post's outcome: what is stored now (null when nothing is) and a plain message (never the token).</summary>
internal sealed record DiscordPostOutcome(DiscordPostResult Result, DiscordPost? Post, string Message);

/// <summary>
/// Posts an Event to Discord (#305): the announcement to the announcement channel and the vote, a native poll, to the
/// poll channel. The button's route and the Automation timer both call <see cref="PostAsync"/>.
/// <para>
/// No double post: the Event's <c>DiscordPosts</c> row is claimed first (inserted, or retaken under its ETag once the
/// last claim is older than <see cref="StaleClaimAge"/>), so only one caller posts; every message also carries a nonce
/// with <c>enforce_nonce</c>, so a resend Discord already saw returns the first message. Each part's ids are stored
/// as soon as Discord answers, so after a failure a retry posts only what is missing. A replace deletes the bot's old
/// messages before it posts new ones, and stops (posting nothing) when it cannot delete one.
/// </para>
/// </summary>
internal sealed class DiscordPostService(
    TableStore<EventEntity> events,
    TableStore<DiscordPostEntity> posts,
    DiscordSettingsStore settings,
    IBotTokenStore tokens,
    DiscordClient discord,
    TimeProvider clock,
    ILogger<DiscordPostService> logger)
{
    /// <summary>A claim this old belongs to a caller that died without finishing; another caller may retake it.</summary>
    public static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(5);

    public const string NoToken = "No bot token is stored. Save it on the Settings page first. Nothing was posted.";
    public const string NoChannels =
        "Save the announcement channel id and the poll channel id on the Settings page first. Nothing was posted.";
    public const string InProgressMessage = "This Event is being posted to Discord right now. Try again in a few minutes.";
    public const string LostMessage =
        "The Event's Discord post was changed or deleted while it was being posted. Check Discord, then reload the Event.";
    public const string InterruptedMessage =
        "The Discord post was interrupted before it was finished. Post again to add what is missing.";

    public async Task<DiscordPostOutcome> PostAsync(Guid eventId, bool replace, CancellationToken ct)
    {
        if (await events.GetAsync(eventId, ct) is not { } evt) return NotFound();
        var now = clock.GetUtcNow();
        var existing = await posts.GetAsync(eventId, ct);
        if (existing is not null && IsClaimed(existing, now)) return InProgress(existing);
        if (existing is { PostedAt: not null } && !replace) return Already(existing);

        var (announcementChannel, pollChannel, error) = await ChannelsAsync(ct);
        if (error is not null) return new(DiscordPostResult.Refused, existing?.ToPost(error), error);
        var plan = DiscordPostPlan.For(evt, now);
        if (plan.Error is { } refused) return new(DiscordPostResult.Refused, existing?.ToPost(refused), refused);

        var row = await ClaimAsync(eventId, existing, now, ct);
        if (row is null)
        {
            // Someone else claimed it between our read and our write.
            var current = await posts.GetAsync(eventId, ct);
            return current is { PostedAt: not null } && !replace ? Already(current) : InProgress(current);
        }

        // The Event may have been deleted since the read above, its delete removing the row before this claim wrote
        // it. Then the claim is the only trace left: it goes, and nothing is sent. A delete after this point removes
        // the row, so the next save fails and the post stops as Lost.
        if (await events.GetAsync(eventId, ct) is null) return await ForgetAsync(eventId);

        var replacing = replace && row.HasAnyMessage();
        if (replacing && await RemoveOldAsync(row, ct) is { } stopped) return stopped;
        return await PostPartsAsync(row, plan, announcementChannel!, pollChannel!, replacing, ct);
    }

    /// <summary>The message the page shows for a stored post.</summary>
    public static string Describe(DiscordPostEntity row) =>
        row.PostedAt is { } at
            ? $"Posted to Discord on {at:yyyy-MM-dd HH:mm} UTC." + (row.NoPollReason.Length > 0 ? $" {row.NoPollReason}" : string.Empty)
            : row.AnnouncementMessageId.Length > 0
                ? "The announcement is posted, but the poll is not yet. Post again to add it."
                : "Not posted yet.";

    private static bool IsClaimed(DiscordPostEntity row, DateTimeOffset now) => row.ClaimedAt is { } at && now - at < StaleClaimAge;

    private static DiscordPostOutcome NotFound() => new(DiscordPostResult.EventNotFound, null, "No Event with that id.");

    // Deletes the claim of an Event that is gone, as the Event's delete does (any ETag). Best effort, and done even
    // when the caller has gone away: a row left behind is logged, never the exception's text.
    private async Task<DiscordPostOutcome> ForgetAsync(Guid eventId)
    {
        try
        {
            await posts.DeleteAsync(eventId, ct: CancellationToken.None);
        }
        catch (Exception)
        {
            logger.LogWarning("The Event {EventId} was deleted while its Discord post was claimed, and its post row could not be deleted.", eventId);
        }
        return NotFound();
    }

    private static DiscordPostOutcome InProgress(DiscordPostEntity? row) =>
        new(DiscordPostResult.InProgress, row?.ToPost(InProgressMessage), InProgressMessage);

    private static DiscordPostOutcome Already(DiscordPostEntity row)
    {
        var message = $"This Event is already posted to Discord (on {row.PostedAt:yyyy-MM-dd HH:mm} UTC). Use Post again (replace) to post it anew.";
        return new(DiscordPostResult.AlreadyPosted, row.ToPost(message), message);
    }

    // The two channels, or why nothing can be posted (no token, a channel not saved).
    private async Task<(string? Announcement, string? Poll, string? Error)> ChannelsAsync(CancellationToken ct)
    {
        if (!await tokens.IsSetAsync(ct)) return (null, null, NoToken);
        var row = await settings.GetAsync(ct);
        if (row is null || !DiscordIds.IsSnowflake(row.AnnouncementChannelId) || !DiscordIds.IsSnowflake(row.PollChannelId))
            return (null, null, NoChannels);
        return (row.AnnouncementChannelId, row.PollChannelId, null);
    }

    // Inserts the row, or retakes an unclaimed or stale one under its ETag. Null when another caller won.
    private async Task<DiscordPostEntity?> ClaimAsync(Guid eventId, DiscordPostEntity? existing, DateTimeOffset now, CancellationToken ct)
    {
        if (existing is null)
        {
            var row = new DiscordPostEntity { Id = eventId, ClaimedAt = now };
            return await posts.TryAddAsync(row, ct) ? row : null;
        }
        existing.ClaimedAt = now;
        return await posts.UpdateAsync(existing, existing.ETag, ct) == UpdateOutcome.Updated ? existing : null;
    }

    // Deletes the bot's old messages (one already gone counts as deleted) and clears the row for the new post. Null
    // when done; otherwise the outcome that stops the replace, with nothing new posted.
    private async Task<DiscordPostOutcome?> RemoveOldAsync(DiscordPostEntity row, CancellationToken ct)
    {
        // From here the old post is no longer whole, whatever happens: a delete that fails leaves an incomplete row
        // that says what is still posted. New nonces: the replacement must be new messages, not the deleted ones
        // Discord might still return within its nonce window.
        row.PostedAt = null;
        row.NoPollReason = string.Empty;
        row.Generation++;
        if (row.PollMessageId.Length > 0)
        {
            var gone = await discord.DeleteMessageAsync(row.PollChannelId, row.PollMessageId, "old poll", ct);
            if (!gone.Ok && gone.Failure != DiscordFailure.NotFound)
                return await FailAsync(row, $"The old poll could not be deleted, so nothing new was posted. {gone.Message}", gone.Failure, ct);
            row.PollChannelId = row.PollMessageId = string.Empty;
            row.SetAnswers([]);
            // The closed vote (#306) belonged to the deleted poll; its result message stays in Discord.
            row.ClosedAt = null;
            row.ResultMessageId = row.ResultNote = row.PickedName = string.Empty;
            row.PickedActivityId = null;
            row.PickedVotes = 0;
            // Stored at once: if the process stops here, the row still says truly what is posted.
            if (!await SaveAsync(row, ct)) return Lost(row);
        }
        if (row.AnnouncementMessageId.Length > 0)
        {
            var gone = await discord.DeleteMessageAsync(row.AnnouncementChannelId, row.AnnouncementMessageId, "old announcement", ct);
            if (!gone.Ok && gone.Failure != DiscordFailure.NotFound)
                return await FailAsync(row, $"The old announcement could not be deleted, so nothing new was posted. {gone.Message}", gone.Failure, ct);
            row.AnnouncementChannelId = row.AnnouncementMessageId = string.Empty;
        }
        return await SaveAsync(row, ct) ? null : Lost(row);
    }

    private async Task<DiscordPostOutcome> PostPartsAsync(DiscordPostEntity row, DiscordPostPlan plan, string announcementChannel,
        string pollChannel, bool replacing, CancellationToken ct)
    {
        if (row.AnnouncementMessageId.Length == 0)
        {
            var nonce = DiscordPostPlan.Nonce(row.Id, 'a', row.Generation);
            var sent = await discord.CreateMessageAsync(announcementChannel,
                new DiscordMessageCreate(plan.Announcement, nonce, true, DiscordAllowedMentions.None, null), "announcement", ct);
            if (!sent.Ok) return await FailAsync(row, $"Nothing was posted: the announcement failed. {sent.Message}", sent.Failure, ct);
            row.AnnouncementChannelId = announcementChannel;
            row.AnnouncementMessageId = sent.Value!.Id;
            if (await KeepAsync(row) is { } notKept) return notKept;
        }

        if (row.PollMessageId.Length == 0)
        {
            if (plan.Poll is not { } poll)
            {
                row.NoPollReason = plan.NoPollReason;
            }
            else
            {
                // A caller that went away sends nothing more: the claim is given up, and the next post adds the poll.
                if (ct.IsCancellationRequested) return await InterruptedAsync(row, "the request was cancelled");
                var nonce = DiscordPostPlan.Nonce(row.Id, 'p', row.Generation);
                var request = new DiscordPollCreate(new DiscordPollMedia(poll.Question),
                    poll.Answers.Select(a => new DiscordPollAnswerCreate(new DiscordPollMedia(a.Text))).ToList(),
                    poll.DurationHours, AllowMultiselect: false, DiscordPollCreate.DefaultLayout);
                var sent = await discord.CreateMessageAsync(pollChannel,
                    new DiscordMessageCreate(null, nonce, true, DiscordAllowedMentions.None, request), "poll", ct);
                if (!sent.Ok)
                    return await FailAsync(row, $"The announcement is posted, but the poll is not. {sent.Message} Post again to add the poll.", sent.Failure, ct);
                row.PollChannelId = pollChannel;
                row.PollMessageId = sent.Value!.Id;
                row.SetAnswers(AnswerMap(row.Id, poll, sent.Value));
                row.NoPollReason = string.Empty;
            }
        }

        row.PostedAt = clock.GetUtcNow();
        row.ClaimedAt = null;
        if (await KeepAsync(row) is { } unsaved) return unsaved;
        var done = row.PollMessageId.Length > 0
            ? $"Posted the announcement and the vote. The vote closes {DiscordPostRules.VoteClosesHoursBefore} hours before the Event starts."
            : $"Posted the announcement. {row.NoPollReason}";
        var message = replacing ? $"Replaced the Discord post. {done}" : done;
        return new(DiscordPostResult.Posted, row.ToPost(message, plan.Notes), message);
    }

    // Discord's answer ids, by position: Discord keeps the order the answers were sent in. When the created message
    // does not list them (it always should), the ids Discord documents it gives (1, 2, ...) are used and it is logged.
    private List<DiscordPollAnswer> AnswerMap(Guid eventId, PlannedPoll poll, DiscordMessage message)
    {
        var sent = message.Poll?.Answers;
        if (sent is null || sent.Count != poll.Answers.Count)
        {
            logger.LogWarning("Discord did not list the poll answers of Event {EventId}; the answer ids are taken as 1 to {Count}.",
                eventId, poll.Answers.Count);
            return poll.Answers.Select((a, i) => new DiscordPollAnswer(i + 1, a.ActivityId)).ToList();
        }
        return poll.Answers.Select((a, i) => new DiscordPollAnswer(sent[i].AnswerId, a.ActivityId)).ToList();
    }

    // Gives the claim up, keeping what was posted, and logs the failure (its kind, never a token).
    private async Task<DiscordPostOutcome> FailAsync(DiscordPostEntity row, string message, DiscordFailure? failure, CancellationToken ct)
    {
        logger.LogWarning("The Discord post of Event {EventId} failed ({Failure}).", row.Id, failure);
        row.ClaimedAt = null;
        await SaveAsync(row, ct);
        return new(DiscordPostResult.Failed, row.ToPost(message), message);
    }

    private DiscordPostOutcome Lost(DiscordPostEntity row)
    {
        logger.LogWarning("The Discord post row of Event {EventId} changed or was deleted while posting. Messages it held: " +
            "announcement {AnnouncementMessageId} in channel {AnnouncementChannelId}, poll {PollMessageId} in channel {PollChannelId}.",
            row.Id, row.AnnouncementMessageId, row.AnnouncementChannelId, row.PollMessageId, row.PollChannelId);
        return new(DiscordPostResult.Failed, row.ToPost(LostMessage), LostMessage);
    }

    // Stores the row right after Discord created a message. CancellationToken.None: the message exists now, so its id
    // is stored even when the caller has gone away. Null when stored; Lost when the row changed or went; Interrupted
    // when the write threw.
    private async Task<DiscordPostOutcome?> KeepAsync(DiscordPostEntity row)
    {
        try
        {
            return await SaveAsync(row, CancellationToken.None) ? null : Lost(row);
        }
        catch (Exception ex)
        {
            // The exception's text is left out on purpose, as everywhere in the Discord code.
            return await InterruptedAsync(row, ex.GetType().Name);
        }
    }

    // A post stopped after Discord created a message: logs the ids Discord gave (not secret; never the token or an
    // exception's text), gives the claim up as best it can, and answers Failed, so the next post adds what is missing.
    private async Task<DiscordPostOutcome> InterruptedAsync(DiscordPostEntity row, string why)
    {
        logger.LogWarning("The Discord post of Event {EventId} stopped after Discord created its messages ({Why}): " +
            "announcement {AnnouncementMessageId} in channel {AnnouncementChannelId}, poll {PollMessageId} in channel {PollChannelId}.",
            row.Id, why, row.AnnouncementMessageId, row.AnnouncementChannelId, row.PollMessageId, row.PollChannelId);
        row.ClaimedAt = null;
        try
        {
            await SaveAsync(row, CancellationToken.None);
        }
        catch (Exception)
        {
            // Best effort: the claim then ends at StaleClaimAge, and the ids are in the line above.
        }
        return new(DiscordPostResult.Failed, row.ToPost(InterruptedMessage), InterruptedMessage);
    }

    private async Task<bool> SaveAsync(DiscordPostEntity row, CancellationToken ct) =>
        await posts.UpdateAsync(row, row.ETag, ct) == UpdateOutcome.Updated;
}
