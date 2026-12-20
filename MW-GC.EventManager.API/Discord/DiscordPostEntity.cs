using System.Text.Json;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>
/// What was posted to Discord for one Event (#305): table <c>DiscordPosts</c>, partition <c>DiscordPost</c>, one row
/// per Event under the Event's id. It is kept apart from the Event row (ADR 0001): an Event save replaces the whole
/// Event row from its request body, so ids stored there could be wiped by a stale edit, and a post would conflict with
/// every Event edit. Deleting the Event deletes this row; the messages in Discord stay.
/// <para>
/// The row is also the claim that stops a double post: whoever inserts it (or retakes it conditionally on its ETag)
/// posts, and <see cref="ClaimedAt"/> says since when. A claim older than <see cref="DiscordPostService.StaleClaimAge"/>
/// belongs to a caller that died and may be retaken.
/// </para>
/// </summary>
public sealed class DiscordPostEntity : EntityBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string AnnouncementChannelId { get; set; } = string.Empty;
    public string AnnouncementMessageId { get; set; } = string.Empty;
    public string PollChannelId { get; set; } = string.Empty;
    public string PollMessageId { get; set; } = string.Empty;

    /// <summary>Set once every part this Event gets is posted; null while a part is missing.</summary>
    public DateTimeOffset? PostedAt { get; set; }

    /// <summary>The claim marker: when a caller took the row to post. Null when nobody is posting.</summary>
    public DateTimeOffset? ClaimedAt { get; set; }

    /// <summary>Why there is no poll (fewer than 2 Selections, or a Winner already chosen); empty when there is one.</summary>
    public string NoPollReason { get; set; } = string.Empty;

    /// <summary>
    /// The poll's answer map as JSON: <c>[{"answerId":1,"activityId":"..."}]</c>, one entry per answer in slot order.
    /// Closing the vote (#306) reads it.
    /// </summary>
    public string PollAnswers { get; set; } = string.Empty;

    /// <summary>Counts the replaces, so the next post's nonces differ from those of the messages it replaced.</summary>
    public int Generation { get; set; }

    // Closing the vote (#306): plain columns on the same row; rows written before them read as an open vote.

    /// <summary>When the vote was closed (picked and posted, ended with no votes, or decided by hand); null while open.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>The result message in the poll channel; empty until Discord answered its create.</summary>
    public string ResultMessageId { get; set; } = string.Empty;

    /// <summary>The tie note, or why nobody was picked; empty for a clear winner.</summary>
    public string ResultNote { get; set; } = string.Empty;

    /// <summary>
    /// The answer the vote picked, stored before the Event's Winner is set so a repeat after a crash finishes with the
    /// same pick and never draws again. Null when nobody was picked.
    /// </summary>
    public Guid? PickedActivityId { get; set; }

    /// <summary>The picked answer's votes.</summary>
    public int PickedVotes { get; set; }

    /// <summary>The picked Selection as "Game: Activity", from the Event's snapshot when it was picked.</summary>
    public string PickedName { get; set; } = string.Empty;

    // Methods, not properties: every public property of a row is a stored column.
    public bool HasAnyMessage() => AnnouncementMessageId.Length > 0 || PollMessageId.Length > 0;

    public List<DiscordPollAnswer> Answers() =>
        PollAnswers.Length == 0 ? [] : JsonSerializer.Deserialize<List<DiscordPollAnswer>>(PollAnswers, Json) ?? [];

    public void SetAnswers(IReadOnlyList<DiscordPollAnswer> answers) =>
        PollAnswers = answers.Count == 0 ? string.Empty : JsonSerializer.Serialize(answers, Json);

    /// <summary>The post as the page sees it, with a message (and the notes of the post that just ran).</summary>
    public DiscordPost ToPost(string message, List<string>? notes = null) => new()
    {
        EventId = Id,
        AnnouncementChannelId = AnnouncementChannelId,
        AnnouncementMessageId = AnnouncementMessageId,
        PollChannelId = PollChannelId,
        PollMessageId = PollMessageId,
        PostedAt = PostedAt,
        NoPollReason = NoPollReason,
        Answers = Answers(),
        Notes = notes ?? [],
        Message = message,
        ClosedAt = ClosedAt,
        WinnerActivityId = PickedActivityId,
        WinnerName = PickedName,
        WinnerVotes = PickedVotes,
        ResultNote = ResultNote,
        ResultMessageId = ResultMessageId,
    };
}
