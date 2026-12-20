namespace MW_GC.EventManager.Shared.Models;

/// <summary>
/// What Event Manager posted to Discord for one Event (#305): the announcement message, the poll message, and the
/// poll's answer map. Discord ids are snowflakes, kept as strings; an empty id means that part is not posted.
/// <see cref="PostedAt"/> is set once every part the Event gets is posted. The API sends this from
/// <c>GET</c> and <c>POST api/events/{id}/discord-post</c>, and with a 409 when the Event is already posted.
/// </summary>
public sealed class DiscordPost
{
    public Guid EventId { get; init; }
    public string AnnouncementChannelId { get; init; } = string.Empty;
    public string AnnouncementMessageId { get; init; } = string.Empty;
    public string PollChannelId { get; init; } = string.Empty;
    public string PollMessageId { get; init; } = string.Empty;

    /// <summary>When the post was finished; null while a part is still missing.</summary>
    public DateTimeOffset? PostedAt { get; init; }

    /// <summary>Why the Event got the announcement only (fewer than 2 Selections, or a Winner already chosen); empty otherwise.</summary>
    public string NoPollReason { get; init; } = string.Empty;

    /// <summary>The poll's answers in slot order: Discord's answer id and the Selection's Activity id (#306 reads it).</summary>
    public List<DiscordPollAnswer> Answers { get; init; } = [];

    /// <summary>Text that was shortened to fit Discord's limits, one note each; only on the answer to a post.</summary>
    public List<string> Notes { get; init; } = [];

    /// <summary>A plain sentence about the post, for the page to show.</summary>
    public string Message { get; init; } = string.Empty;

    // Closing the vote (#306).

    /// <summary>When the vote was closed; null while it is open.</summary>
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>The Activity the vote picked; null when nobody was picked (no votes, or the Winner was chosen by hand).</summary>
    public Guid? WinnerActivityId { get; init; }

    /// <summary>The picked Selection as "Game: Activity"; empty when nobody was picked.</summary>
    public string WinnerName { get; init; } = string.Empty;

    /// <summary>The picked answer's votes.</summary>
    public int WinnerVotes { get; init; }

    /// <summary>The tie note, or why nobody was picked; empty for a clear winner.</summary>
    public string ResultNote { get; init; } = string.Empty;

    /// <summary>The result message posted in the poll channel; empty when none was posted.</summary>
    public string ResultMessageId { get; init; } = string.Empty;
}

/// <summary>
/// The wording of a closed vote (#306), shared by the API, which posts and stores it, and the Event's details, which
/// show <see cref="ResultLine"/>.
/// </summary>
public static class DiscordVoteText
{
    public const string NobodyVoted = "Nobody voted. Pick the winner by hand.";
    public const string StillCounting = "Discord is still counting. Try again in a minute.";

    public static string Votes(int count) => count == 1 ? "1 vote" : $"{count} votes";

    public static string Tie(int answers, int votes) =>
        $"It was a tie between {answers} answers with {Votes(votes)} each, so the winner was drawn at random.";

    /// <summary>The line the page shows for a closed vote; null while the vote is open.</summary>
    public static string? ResultLine(DiscordPost post)
    {
        if (post.ClosedAt is null) return null;
        var line = post.WinnerName.Length > 0
            ? $"The vote is closed: {post.WinnerName} wins ({Votes(post.WinnerVotes)})."
            : "The vote is closed.";
        return post.ResultNote.Length > 0 ? $"{line} {post.ResultNote}" : line;
    }
}

/// <summary>One poll answer: Discord's <c>answer_id</c> and the Activity of the Selection it stands for.</summary>
public sealed record DiscordPollAnswer(int AnswerId, Guid ActivityId);

/// <summary>
/// The limits of a Discord post (#305), shared by the API, which applies them, and the Settings page, which states
/// the Automation window. The poll limits are from Discord's poll create request (duration, in hours, minimum 1 and
/// maximum 768, that is 32 days; 300 characters for the question and 55 for an answer; at most 10 answers).
/// </summary>
public static class DiscordPostRules
{
    /// <summary>The vote closes this many hours before the Event starts (#9).</summary>
    public const int VoteClosesHoursBefore = 24;

    /// <summary>Discord's shortest poll, in hours.</summary>
    public const int PollMinimumHours = 1;

    /// <summary>Discord's longest poll, in hours (32 days).</summary>
    public const int PollMaximumHours = 768;

    /// <summary>The nearest an Event can be and still get a poll: the vote's close plus Discord's shortest poll.</summary>
    public const int MinimumLeadHours = VoteClosesHoursBefore + PollMinimumHours;

    /// <summary>Automation posts an Event once it is this many days away or fewer (Nerd's call).</summary>
    public const int AutomationWindowDays = 7;

    /// <summary>Automation posts at most this many Events per run, so a backlog cannot flood the channel.</summary>
    public const int AutomationMaxPerRun = 5;

    /// <summary>Automation runs every this many minutes.</summary>
    public const int AutomationEveryMinutes = 15;
}
