using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>The answer a closed vote picked: its stored map entry, its votes, and how many answers shared the top.</summary>
internal sealed record VotePick(DiscordPollAnswer Answer, int Votes, int Tied);

/// <summary>
/// Counts a finished poll (#306) by Discord's answer ids through the stored answer map, never by position or text.
/// An answer with no entry in <c>answer_counts</c> has no votes (Discord's poll resource says so).
/// </summary>
internal static class DiscordVoteTally
{
    /// <summary>
    /// The answer with the most votes; a tie is drawn at random among the tied answers (one draw from
    /// <paramref name="random"/>, by their order in the map). Null when nobody voted for any answer in the map.
    /// </summary>
    public static VotePick? Pick(IReadOnlyList<DiscordPollAnswer> answers, IReadOnlyList<DiscordPollAnswerCount>? counts, Random random)
    {
        var votes = answers.Select(a => (Answer: a, Votes: counts?.Where(c => c.Id == a.AnswerId).Sum(c => c.Count) ?? 0)).ToList();
        var top = votes.Count == 0 ? 0 : votes.Max(v => v.Votes);
        if (top <= 0) return null;
        var tied = votes.Where(v => v.Votes == top).ToList();
        var pick = tied.Count == 1 ? tied[0] : tied[random.Next(tied.Count)];
        return new VotePick(pick.Answer, top, tied.Count);
    }
}
