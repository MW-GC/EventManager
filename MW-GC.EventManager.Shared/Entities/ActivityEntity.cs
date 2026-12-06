using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.Shared.Entities;

public class ActivityEntity : EntityBase
{
    /// <summary>The most players a minimum or maximum may hold (#98); also the players tonight Filter's limit.</summary>
    public const int MaxPlayerCount = 99;

    /// <summary>The longest duration in minutes (24 hours, #98); also the longest duration Filter's limit.</summary>
    public const int MaxDurationMinutes = 1440;

    /// <summary>The message for a minimum players above the maximum, shown by the API and the Activities editor.</summary>
    public const string MinAboveMaxMessage = "Minimum players cannot be more than maximum players.";

    public Guid GameId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Rules { get; set; } = string.Empty;
    public List<Guid> ThemeIds { get; set; } = [];
    public List<Guid> HolidayIds { get; set; } = [];
    public string SetupRequirements { get; set; } = string.Empty;

    // Players and duration (#98), each optional (null is not set). A row stored before they existed has no
    // such columns and reads back with all three null: no migration.
    public int? MinPlayers { get; set; }
    public int? MaxPlayers { get; set; }
    public int? DurationMinutes { get; set; }

    // An Activity's Comments are rows of their own (CommentEntity, ADR 0001). The old single text
    // left this class in #133. A stored row may still hold its column, which nothing reads since the one-time
    // conversion to Comments was removed (#247).
}
