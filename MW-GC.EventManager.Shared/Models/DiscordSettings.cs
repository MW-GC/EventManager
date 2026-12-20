using System.Text.Json.Serialization;

namespace MW_GC.EventManager.Shared.Models;

/// <summary>Whether a Discord bot token is stored. The token itself never leaves the API.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DiscordTokenStatus>))]
public enum DiscordTokenStatus
{
    NotSet,
    Set,
}

/// <summary>
/// The Discord settings an admin edits on the Settings page (#304): the server (guild) and the two channels the
/// bot uses, and the Automation switch. Ids are Discord snowflakes, kept as strings because they pass the
/// largest whole number JavaScript holds exactly. <see cref="TokenStatus"/> is filled in by the API on a read
/// and ignored on a save: the token has its own write-only route.
/// </summary>
public sealed class DiscordSettings
{
    public string GuildId { get; set; } = string.Empty;
    public string AnnouncementChannelId { get; set; } = string.Empty;
    public string PollChannelId { get; set; } = string.Empty;

    /// <summary>Off until an admin turns it on. Nothing runs on its own while it is off.</summary>
    public bool AutomationEnabled { get; set; }

    /// <summary>Closing votes automatically (#306): off until an admin turns it on.</summary>
    public bool CloseVoteAutomation { get; set; }

    public DiscordTokenStatus TokenStatus { get; init; }

    /// <summary>The message for every id that is not empty and not a Discord id, by field; empty when all are fine.</summary>
    public IReadOnlyList<(string Field, string Message)> Validate()
    {
        var errors = new List<(string, string)>();
        foreach (var (field, label, value) in Ids())
            if (DiscordIds.Message(label, value) is { } message) errors.Add((field, message));
        return errors;
    }

    /// <summary>The three ids with their property names and labels, in the order the page shows them.</summary>
    public IEnumerable<(string Field, string Label, string Value)> Ids() =>
    [
        (nameof(GuildId), DiscordIds.GuildLabel, GuildId),
        (nameof(AnnouncementChannelId), DiscordIds.AnnouncementChannelLabel, AnnouncementChannelId),
        (nameof(PollChannelId), DiscordIds.PollChannelLabel, PollChannelId),
    ];
}

/// <summary>The rule for a Discord id field: empty, or 17 to 20 digits (a snowflake).</summary>
public static class DiscordIds
{
    public const string GuildLabel = "Server id";
    public const string AnnouncementChannelLabel = "Announcement channel id";
    public const string PollChannelLabel = "Poll channel id";
    public const int MinLength = 17;
    public const int MaxLength = 20;

    /// <summary>True for 17 to 20 ASCII digits.</summary>
    public static bool IsSnowflake(string? value) =>
        value is { Length: >= MinLength and <= MaxLength } && value.All(char.IsAsciiDigit);

    /// <summary>Null for an empty value or a snowflake (spaces around it are ignored); otherwise the message, which names the field.</summary>
    public static string? Message(string label, string? value) =>
        string.IsNullOrWhiteSpace(value) || IsSnowflake(value.Trim())
            ? null
            : $"{label} must be empty or a Discord id ({MinLength} to {MaxLength} digits).";
}

/// <summary>How one step of the connection check ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DiscordCheckOutcome>))]
public enum DiscordCheckOutcome
{
    Ok,
    Failed,

    /// <summary>The step could not run (an earlier step failed or a setting is empty), or Discord gave no answer to check.</summary>
    NotChecked,
}

/// <summary>One named step of the connection check, with a plain message.</summary>
public sealed record DiscordCheckStep(string Name, DiscordCheckOutcome Outcome, string Message);
