using System.Globalization;
using System.Numerics;
using MW_GC.EventManager.Shared.Announcements;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>One poll answer to send: its text and the Activity of the Selection it stands for.</summary>
internal sealed record PlannedAnswer(string Text, Guid ActivityId);

/// <summary>The poll to send: question, answers in slot order, and duration in hours.</summary>
internal sealed record PlannedPoll(string Question, IReadOnlyList<PlannedAnswer> Answers, int DurationHours);

/// <summary>
/// What one post of an Event sends (#305), worked out from the Event and the clock alone before anything is written
/// or sent: the announcement text, the poll (or why there is none) and a note for every text shortened to fit.
/// <see cref="Error"/> is set when nothing may be posted (the Event started, is too close or too far for the poll).
/// </summary>
internal sealed record DiscordPostPlan(string Announcement, PlannedPoll? Poll, string NoPollReason, List<string> Notes, string? Error)
{
    /// <summary>Discord's longest message content (Create Message: "up to 2000 characters").</summary>
    public const int MaxContentLength = 2000;

    /// <summary>Discord's longest poll question.</summary>
    public const int MaxQuestionLength = 300;

    /// <summary>Discord's longest poll answer.</summary>
    public const int MaxAnswerLength = 55;

    /// <summary>Discord's most answers in one poll.</summary>
    public const int MaxAnswers = 10;

    /// <summary>Discord's longest nonce.</summary>
    public const int MaxNonceLength = 25;

    public const string Ellipsis = "…";
    public const string FewerThanTwo = "The Event has fewer than 2 Selections, so there is nothing to vote on: only the announcement is posted.";
    public const string WinnerChosen = "The Event already has a Winner, so there is no vote: only the announcement is posted.";

    public static DiscordPostPlan For(EventEntity e, DateTimeOffset now)
    {
        var notes = new List<string>();
        var announcement = FitAnnouncement(AnnouncementText.For(e), notes);
        var hours = (e.Date - now).TotalHours;
        if (hours <= 0)
            return Refused($"The Event has already started ({Hours(-hours)} ago). Nothing was posted.");

        var noPoll = e.Selections.Count < 2 ? FewerThanTwo : e.WinnerActivityId is not null ? WinnerChosen : string.Empty;
        if (noPoll.Length > 0) return new(announcement, null, noPoll, notes, null);

        var duration = (int)Math.Floor(hours) - DiscordPostRules.VoteClosesHoursBefore;
        if (duration < DiscordPostRules.PollMinimumHours)
            return Refused(
                $"The Event starts in {Hours(hours)}. The vote closes {DiscordPostRules.VoteClosesHoursBefore} hours before the start and " +
                $"a Discord poll runs at least {DiscordPostRules.PollMinimumHours} hour, so the Event must be at least " +
                $"{DiscordPostRules.MinimumLeadHours} hours away. Nothing was posted.");
        if (duration > DiscordPostRules.PollMaximumHours)
            return Refused(
                $"The Event starts in {Hours(hours)}. A Discord poll runs at most {DiscordPostRules.PollMaximumHours} hours (32 days), " +
                $"so post it once the Event is at most {DiscordPostRules.PollMaximumHours + DiscordPostRules.VoteClosesHoursBefore} hours away. " +
                "Nothing was posted.");

        var question = Fit(Flat($"Vote: what do we play at {e.Name}?"), MaxQuestionLength, out var cut);
        if (cut) notes.Add($"The poll question was shortened to Discord's {MaxQuestionLength} characters.");
        return new(announcement, new PlannedPoll(question, Answers(e.Selections, notes), duration), string.Empty, notes, null);

        DiscordPostPlan Refused(string error) => new(announcement, null, string.Empty, notes, error);
    }

    /// <summary>
    /// One answer per Selection in slot order, "Game: Activity", each at most <see cref="MaxAnswerLength"/>
    /// characters. At most <see cref="MaxAnswers"/>: a guard only, since an Event holds at most
    /// <see cref="EventEntity.MaximumSelections"/> Selections.
    /// </summary>
    internal static List<PlannedAnswer> Answers(IReadOnlyList<Selection> selections, List<string> notes)
    {
        if (selections.Count > MaxAnswers)
            notes.Add($"Discord allows {MaxAnswers} answers: the last {selections.Count - MaxAnswers} Selections are not in the poll.");
        var answers = new List<PlannedAnswer>();
        foreach (var (selection, index) in selections.Take(MaxAnswers).Select((s, i) => (s, i)))
        {
            var text = Fit(Flat($"{selection.Game.Name}: {selection.Activity.Name}"), MaxAnswerLength, out var cut);
            if (cut) notes.Add($"Answer {index + 1} was shortened to Discord's {MaxAnswerLength} characters: \"{text}\".");
            answers.Add(new PlannedAnswer(text, selection.Activity.Id));
        }
        return answers;
    }

    /// <summary>
    /// <paramref name="text"/> when it fits in <paramref name="max"/> characters, otherwise its start and an ellipsis,
    /// <paramref name="max"/> characters in all. A surrogate pair is never split.
    /// </summary>
    internal static string Fit(string text, int max, out bool cut)
    {
        cut = text.Length > max;
        if (!cut) return text;
        var keep = max - Ellipsis.Length;
        if (char.IsHighSurrogate(text[keep - 1])) keep--;
        return text[..keep].TrimEnd() + Ellipsis;
    }

    /// <summary>
    /// The announcement within <see cref="MaxContentLength"/> characters. Longer text (possible only with long names
    /// that are mostly markdown characters, each escaped) loses whole Selection lines from the end, and ends with an
    /// ellipsis line; a line is never cut, so no escape or markdown is left half open.
    /// </summary>
    internal static string FitAnnouncement(string text, List<string> notes)
    {
        if (text.Length <= MaxContentLength) return text;
        var lines = text.Split('\n').ToList();
        var dropped = 0;
        while (lines.Count > 1 && string.Join("\n", lines.Append(Ellipsis)).Length > MaxContentLength)
        {
            lines.RemoveAt(lines.Count - 1);
            dropped++;
        }
        notes.Add($"The announcement was longer than Discord's {MaxContentLength} characters: its last {dropped} lines were left out.");
        return string.Join("\n", lines.Append(Ellipsis));
    }

    /// <summary>
    /// The nonce of one part of one Event's post: the part's letter (<c>a</c> announcement, <c>p</c> poll), the replace
    /// generation (base 36, one character) and the Event id in base 62 (22 characters): 24 characters, within Discord's
    /// 25. The same Event, part and generation always give the same nonce, so with <c>enforce_nonce</c> a resend within
    /// Discord's window returns the message already created instead of a second one.
    /// </summary>
    internal static string Nonce(Guid eventId, char part, int generation)
    {
        const string Digits = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var value = new BigInteger(eventId.ToByteArray(), isUnsigned: true);
        var id = new char[22];
        for (var i = id.Length - 1; i >= 0; i--)
        {
            id[i] = Digits[(int)(value % 62)];
            value /= 62;
        }
        return $"{part}{Digits[generation % 36]}{new string(id)}";
    }

    // A name as one line: a line break would end the poll text early.
    private static string Flat(string text) => text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

    private static string Hours(double hours) =>
        hours < 1 ? "less than an hour" : $"{Math.Floor(hours).ToString(CultureInfo.InvariantCulture)} hours";
}
