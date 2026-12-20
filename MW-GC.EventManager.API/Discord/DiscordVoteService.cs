using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Announcements;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>How one close of a vote ended.</summary>
internal enum DiscordCloseResult
{
    /// <summary>The vote is closed now: a winner set and posted, or nobody picked (no votes, or the answer is gone) (200).</summary>
    Closed,

    /// <summary>The vote was closed before; nothing was sent (409).</summary>
    AlreadyClosed,

    /// <summary>A Winner was chosen by hand while the vote closed: it stays, the row is closed, nothing is posted (409).</summary>
    AlreadyDecided,

    /// <summary>Discord is still counting, the Event changed meanwhile, or another close runs; nothing was set (409).</summary>
    TryAgain,

    /// <summary>The poll is still running and the caller did not ask to end it (the timer only).</summary>
    NotEnded,

    /// <summary>No Event with that id, or nothing of it is posted (404).</summary>
    NotFound,

    /// <summary>Nothing to close: no token, no poll, the poll not posted yet, or the Event has a Winner already (422).</summary>
    Refused,

    /// <summary>Discord refused or could not be reached; what was done before is kept (502).</summary>
    Failed,
}

/// <summary>One close's outcome: what is stored now (null when nothing is), a plain message, and Discord's failure kind.</summary>
internal sealed record DiscordCloseOutcome(DiscordCloseResult Result, DiscordPost? Post, string Message, DiscordFailure? Failure = null);

/// <summary>
/// Closes an Event's Discord vote and picks its Winner (#306). The button's route and the timer both call
/// <see cref="CloseAsync"/>; only the button ends a running poll early (End Poll). The vote is counted only once the
/// poll has ended and Discord's final tally is done (<c>is_finalized</c>), by Discord's answer ids through the stored
/// answer map. Most votes wins; a tie is drawn at random; no votes picks nobody and the Event keeps its Selections.
/// <para>
/// Safe to repeat after a crash at any step: (1) read the results; (2) pick, and store the pick on the row, so a
/// repeat never draws again and the winner never changes; (3) set the Event's Winner, conditional on the Event's
/// ETag (a Winner chosen by hand meanwhile stays); (4) post the result message with its own nonce and
/// <c>enforce_nonce</c>, so a resend within Discord's nonce window (a few minutes) returns the first message; (5)
/// store its id and the closed time. One result message is guaranteed only for a repeat inside that window: if the
/// message was posted but its id not stored, a later repeat (the timer's, 15 minutes on) can post it a second time,
/// and an admin can delete the extra one. A closed row is never touched again and makes no Discord call.
/// </para>
/// </summary>
internal sealed class DiscordVoteService(
    TableStore<EventEntity> events,
    TableStore<DiscordPostEntity> posts,
    IBotTokenStore tokens,
    DiscordClient discord,
    TimeProvider clock,
    Random random,
    ILogger<DiscordVoteService> logger)
{
    /// <summary>The nonce letter of the result message (<c>a</c> and <c>p</c> are the announcement's and the poll's).</summary>
    public const char ResultNonce = 'r';

    public const string NoEvent = "No Event with that id.";
    public const string NothingPosted = "Nothing of this Event is posted to Discord, so there is no vote to close.";
    public const string NoPoll = "This Event was posted without a vote, so there is no vote to close.";
    public const string PollNotPosted = "The vote is not posted yet. Post the Event to Discord first.";
    public const string NoToken = "No bot token is stored. Save it on the Settings page first. Nothing was closed.";
    public const string WinnerAlready = "This Event already has a Winner, so its vote is not used. Nothing was closed.";
    public const string WinnerGone = "The answer with the most votes is no longer one of the Event's Selections. Pick the winner by hand.";
    public const string DecidedByHand = "A Winner was chosen by hand while the vote was closing, so it stays.";
    public const string ChangedMeanwhile = "The Event was changed while the vote was closing, so nothing was overwritten. Close the vote again.";
    public const string Busy = "Another close of this vote is running. Try again in a minute.";
    public const string StillOpen = "The vote is still open.";
    public const string Interrupted = "The result is posted, but it could not be stored. Close the vote again to finish.";
    public const string LostMessage = "The result is posted, but the Event's Discord post changed meanwhile. Check Discord, then reload the Event.";

    /// <param name="endEarly">The button: a poll still running is ended now. The timer leaves it running.</param>
    public async Task<DiscordCloseOutcome> CloseAsync(Guid eventId, bool endEarly, CancellationToken ct)
    {
        if (await events.GetAsync(eventId, ct) is not { } evt) return new(DiscordCloseResult.NotFound, null, NoEvent);
        var row = await posts.GetAsync(eventId, ct);
        if (row is null || !row.HasAnyMessage()) return new(DiscordCloseResult.NotFound, row?.ToPost(NothingPosted), NothingPosted);
        if (row.ClosedAt is { } closed) return Outcome(DiscordCloseResult.AlreadyClosed, row, $"The vote was already closed on {closed:yyyy-MM-dd HH:mm} UTC.");
        if (row.PollMessageId.Length == 0) return Outcome(DiscordCloseResult.Refused, row, row.PostedAt is null ? PollNotPosted : NoPoll);
        if (!await tokens.IsSetAsync(ct)) return Outcome(DiscordCloseResult.Refused, row, NoToken);

        if (row.PickedActivityId is null)
        {
            // A pick stored by an earlier run is finished below whatever the Event says now; without one, a Winner
            // chosen by hand means the vote is not used.
            if (evt.WinnerActivityId is not null) return Outcome(DiscordCloseResult.Refused, row, WinnerAlready);
            if (await PickAsync(row, evt, endEarly, ct) is { } stopped) return stopped;
        }
        return await FinishAsync(row, evt, ct);
    }

    // Steps 1 and 2: reads the poll (ends it first for the button), counts it and stores the pick. Null to go on.
    private async Task<DiscordCloseOutcome?> PickAsync(DiscordPostEntity row, EventEntity evt, bool endEarly, CancellationToken ct)
    {
        var read = await discord.GetMessageAsync(row.PollChannelId, row.PollMessageId, "vote", ct);
        if (!read.Ok) return Fail(row, ReadFailed(read), read.Failure);
        var poll = read.Value!.Poll;
        if (poll is null) return Fail(row, "Discord's answer for the vote has no poll in it. Nothing was picked.", DiscordFailure.Unexpected);

        if (poll.Expiry is not { } expiry || expiry > clock.GetUtcNow())
        {
            if (!endEarly) return Outcome(DiscordCloseResult.NotEnded, row, StillOpen);
            var ended = await discord.ExpirePollAsync(row.PollChannelId, row.PollMessageId, ct);
            if (!ended.Ok) return Fail(row, $"The vote could not be ended in Discord. {ended.Message} Nothing was picked.", ended.Failure);
            poll = ended.Value!.Poll;
        }
        // Discord's final tally runs after the poll ends: until it is done the counts may be off.
        if (poll?.Results is not { IsFinalized: true } results) return Outcome(DiscordCloseResult.TryAgain, row, DiscordVoteText.StillCounting);

        var pick = DiscordVoteTally.Pick(row.Answers(), results.AnswerCounts, random);
        var selection = pick is null ? null : evt.Selections.FirstOrDefault(s => s.Activity.Id == pick.Answer.ActivityId);
        if (pick is null || selection is null)
        {
            // Nobody is picked: the Event keeps its Selections, and the row says why. Nothing is posted.
            row.ClosedAt = clock.GetUtcNow();
            row.ResultNote = pick is null ? DiscordVoteText.NobodyVoted : WinnerGone;
            return await SaveAsync(row, ct) ? Closed(row) : Raced(row.Id);
        }
        row.PickedActivityId = selection.Activity.Id;
        row.PickedVotes = pick.Votes;
        row.PickedName = $"{selection.Game.Name}: {selection.Activity.Name}";
        row.ResultNote = pick.Tied > 1 ? DiscordVoteText.Tie(pick.Tied, pick.Votes) : string.Empty;
        return await SaveAsync(row, ct) ? null : Raced(row.Id);
    }

    // Step 3: the Event's Winner, then the message. A Winner chosen by hand is never overwritten.
    private async Task<DiscordCloseOutcome> FinishAsync(DiscordPostEntity row, EventEntity evt, CancellationToken ct)
    {
        var picked = row.PickedActivityId!.Value;
        if (evt.WinnerActivityId is null)
        {
            evt.WinnerActivityId = picked;
            evt.NormalizeWinner();
            if (evt.WinnerActivityId != picked) return await CloseWithoutWinnerAsync(row, DiscordCloseResult.Closed, WinnerGone, ct);
            switch (await events.UpdateAsync(evt, evt.ETag, ct))
            {
                case UpdateOutcome.NotFound:
                    return new(DiscordCloseResult.NotFound, null, NoEvent);
                case UpdateOutcome.Conflict:
                    if (await events.GetAsync(evt.Id, ct) is not { } current) return new(DiscordCloseResult.NotFound, null, NoEvent);
                    if (current.WinnerActivityId is null) return Outcome(DiscordCloseResult.TryAgain, row, ChangedMeanwhile);
                    evt = current;
                    break;
            }
        }
        if (evt.WinnerActivityId != picked) return await CloseWithoutWinnerAsync(row, DiscordCloseResult.AlreadyDecided, DecidedByHand, ct);
        return await PostResultAsync(row, evt, ct);
    }

    // Steps 4 and 5. The same nonce on every try: a resend inside Discord's nonce window returns the message it created.
    private async Task<DiscordCloseOutcome> PostResultAsync(DiscordPostEntity row, EventEntity evt, CancellationToken ct)
    {
        var text = $"The vote for {AnnouncementText.Escape(evt.Name)} is closed: {AnnouncementText.Escape(row.PickedName)} wins " +
            $"({DiscordVoteText.Votes(row.PickedVotes)}).";
        if (row.ResultNote.Length > 0) text += $" {row.ResultNote}";
        var nonce = DiscordPostPlan.Nonce(row.Id, ResultNonce, row.Generation);
        var sent = await discord.CreateMessageAsync(row.PollChannelId,
            new DiscordMessageCreate(text, nonce, true, DiscordAllowedMentions.None, null), "result message", ct);
        if (!sent.Ok)
            return Fail(row, $"The Winner is set, but the result message could not be posted. {sent.Message} Close the vote again to post it.", sent.Failure);

        row.ResultMessageId = sent.Value!.Id;
        row.ClosedAt = clock.GetUtcNow();
        try
        {
            // CancellationToken.None: the message exists now, so its id is stored even when the caller has gone away.
            if (!await SaveAsync(row, CancellationToken.None)) return Kept(row, "changed or was deleted", LostMessage);
        }
        catch (Exception ex)
        {
            // The exception's text is left out on purpose, as everywhere in the Discord code.
            return Kept(row, ex.GetType().Name, Interrupted);
        }
        return Closed(row);
    }

    private async Task<DiscordCloseOutcome> CloseWithoutWinnerAsync(DiscordPostEntity row, DiscordCloseResult result, string note, CancellationToken ct)
    {
        row.PickedActivityId = null;
        row.PickedVotes = 0;
        row.PickedName = string.Empty;
        row.ResultNote = note;
        row.ClosedAt = clock.GetUtcNow();
        if (!await SaveAsync(row, ct)) return Raced(row.Id);
        var message = DiscordVoteText.ResultLine(row.ToPost(string.Empty))!;
        return new(result, row.ToPost(message), message);
    }

    private static DiscordCloseOutcome Closed(DiscordPostEntity row)
    {
        var message = DiscordVoteText.ResultLine(row.ToPost(string.Empty))!;
        return new(DiscordCloseResult.Closed, row.ToPost(message), message);
    }

    private static DiscordCloseOutcome Outcome(DiscordCloseResult result, DiscordPostEntity row, string message) => new(result, row.ToPost(message), message);

    // A row write lost to another caller closing the same vote: the row in hand is not what is stored, so the answer
    // carries no post, and nothing more is done.
    private static DiscordCloseOutcome Raced(Guid eventId) => new(DiscordCloseResult.TryAgain, new DiscordPost { EventId = eventId, Message = Busy }, Busy);

    private DiscordCloseOutcome Fail(DiscordPostEntity row, string message, DiscordFailure? failure)
    {
        logger.LogWarning("Closing the Discord vote of Event {EventId} failed ({Failure}).", row.Id, failure);
        return new(DiscordCloseResult.Failed, row.ToPost(message), message, failure);
    }

    // The result message exists but its id could not be stored: logs the id (not secret; never the token or an
    // exception's text). The pick stays on the row, so the next close posts with the same nonce and stores it.
    private DiscordCloseOutcome Kept(DiscordPostEntity row, string why, string message)
    {
        logger.LogWarning("Closing the Discord vote of Event {EventId} stopped after its result message {MessageId} in channel {ChannelId} was posted ({Why}).",
            row.Id, row.ResultMessageId, row.PollChannelId, why);
        return new(DiscordCloseResult.Failed, null, message);
    }

    private static string ReadFailed(DiscordResult<DiscordMessage> read) => read.Failure switch
    {
        DiscordFailure.MissingAccess => "The bot may not read the vote (403). Give it View Channel and Read Message History in the poll channel. Nothing was picked.",
        DiscordFailure.NotFound => "Discord found no vote message (404): it was deleted, or the bot cannot see the poll channel. Nothing was picked.",
        _ => $"The vote could not be read from Discord. {read.Message} Nothing was picked.",
    };

    private async Task<bool> SaveAsync(DiscordPostEntity row, CancellationToken ct) =>
        await posts.UpdateAsync(row, row.ETag, ct) == UpdateOutcome.Updated;
}
