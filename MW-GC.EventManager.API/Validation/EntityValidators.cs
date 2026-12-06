using MW_GC.EventManager.Shared.Entities;

namespace MW_GC.EventManager.API.Validation;

// One validator per entity, called by BOTH the create and the update route so the rules
// cannot drift. Each one normalises the entity in place (trimmed names, non-null id lists)
// and returns the first error, naming the field, or null when the entity may be stored.

internal static class GameValidator
{
    public static string? Validate(GameEntity game)
    {
        var error = FieldRules.Name(game.Name, out var name);
        game.Name = name;
        return error
            ?? FieldRules.MaxLength(game.Website, nameof(GameEntity.Website), FieldRules.UrlMaxLength)
            ?? FieldRules.HttpAddress(game.Website, nameof(GameEntity.Website))
            ?? FieldRules.MaxLength(game.ImageUrl, nameof(GameEntity.ImageUrl), FieldRules.UrlMaxLength)
            ?? FieldRules.MaxLength(game.IconUrl, nameof(GameEntity.IconUrl), FieldRules.UrlMaxLength);
    }
}

internal static class ThemeValidator
{
    public static string? Validate(ThemeEntity theme)
    {
        var error = FieldRules.Name(theme.Name, out var name);
        theme.Name = name;
        return error;
    }
}

internal static class HolidayValidator
{
    public static string? Validate(HolidayEntity holiday)
    {
        var error = FieldRules.Name(holiday.Name, out var name);
        holiday.Name = name;
        return error;
    }
}

internal static class ActivityValidator
{
    public const string GameNotFoundMessage = "Game not found.";

    /// <summary>The most players a minimum or maximum may hold (#98).</summary>
    public const int MaxPlayerCount = ActivityEntity.MaxPlayerCount;

    /// <summary>The longest duration in minutes (24 hours, #98).</summary>
    public const int MaxDurationMinutes = ActivityEntity.MaxDurationMinutes;

    public const string MinAboveMaxMessage = ActivityEntity.MinAboveMaxMessage;

    /// <summary>
    /// Checks the fields that need no storage lookup. The caller still checks that
    /// <see cref="ActivityEntity.GameId"/> names an existing Game.
    /// </summary>
    public static string? Validate(ActivityEntity activity)
    {
        // Lenient: a missing or null id list is stored as an empty, de-duplicated list.
        activity.ThemeIds = activity.ThemeIds?.Distinct().ToList() ?? [];
        activity.HolidayIds = activity.HolidayIds?.Distinct().ToList() ?? [];

        var error = FieldRules.Name(activity.Name, out var name);
        activity.Name = name;
        return error
            ?? (activity.GameId == Guid.Empty ? $"{nameof(ActivityEntity.GameId)} is required." : null)
            ?? FieldRules.MaxLength(activity.Description, nameof(ActivityEntity.Description), FieldRules.TextMaxLength)
            ?? FieldRules.MaxLength(activity.Rules, nameof(ActivityEntity.Rules), FieldRules.TextMaxLength)
            ?? FieldRules.MaxLength(activity.SetupRequirements, nameof(ActivityEntity.SetupRequirements), FieldRules.TextMaxLength)
            ?? PlayersAndDuration(activity);
    }

    /// <summary>
    /// Players and duration (#98): each optional, otherwise a whole number from 1 to its limit; then the minimum
    /// at most the maximum when both are set. Messages name each field as the Activities form labels it.
    /// </summary>
    private static string? PlayersAndDuration(ActivityEntity activity) =>
        InRangeFromOne(activity.MinPlayers, "Minimum players", MaxPlayerCount)
        ?? InRangeFromOne(activity.MaxPlayers, "Maximum players", MaxPlayerCount)
        ?? InRangeFromOne(activity.DurationMinutes, "Duration in minutes", MaxDurationMinutes)
        ?? (activity.MinPlayers > activity.MaxPlayers ? MinAboveMaxMessage : null);

    // A range check: null, or 1 to max. An int? is always whole; a fractional JSON number is the malformed body.
    internal static string? InRangeFromOne(int? value, string field, int max) =>
        value is < 1 || value > max ? $"{field} must be a whole number from 1 to {max}." : null;
}

internal static class CommentValidator
{
    public const string TextRequiredMessage = "Comment text is required.";
    public const string EventNotFoundMessage = "Event not found.";

    /// <summary>
    /// The Comment text rule, shared by add and edit: trimmed, non-empty and at most
    /// <see cref="FieldRules.CommentTextMaxLength"/> characters. The caller checks that the
    /// Activity and any Event exist.
    /// </summary>
    public static string? ValidateText(string? text, out string trimmed)
    {
        trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return TextRequiredMessage;
        return FieldRules.MaxLength(trimmed, "Comment text", FieldRules.CommentTextMaxLength);
    }
}

internal static class EventValidator
{
    /// <summary>The Event name rule, then the existing selection rules (messages unchanged).</summary>
    public static string? Validate(EventEntity evt)
    {
        var error = FieldRules.Name(evt.Name, out var name);
        evt.Name = name;
        return error ?? evt.ValidateSelections();
    }
}

internal static class SeriesValidator
{
    public const string StartRequiredMessage = "Start is required.";
    public const string RuleRequiredMessage = "Repeat must be a known rule.";
    public const string EndMessage = MW_GC.EventManager.Shared.Series.RecurrenceSeries.EndMessage;
    public const int MaxSlots = EventEntity.MaximumSelections;
    public static readonly string SlotCountMessage = $"Slot count must be from 1 to {MaxSlots}.";

    /// <summary>The first and last year a Series' start and end may fall in, read at the offset they are written in.</summary>
    public const int FirstYear = 2000, LastYear = 2100;
    public static readonly string StartRangeMessage = $"Start must be in the years {FirstYear} to {LastYear}.";
    public static readonly string EndRangeMessage = $"End must be in the years {FirstYear} to {LastYear}.";

    /// <summary>
    /// A Series' name, start, rule, end, slot count, then the avoid recent, players tonight and longest duration
    /// Filters, in that order; the first failure wins. The start and
    /// the end must fall in the years <see cref="FirstYear"/> to <see cref="LastYear"/>, so the generator never
    /// steps past the last date a <see cref="DateTimeOffset"/> holds. The Filter id lists are lenient, as an
    /// Activity's are: a missing list is stored empty and duplicates are removed. The three number Filters are
    /// off (null) or a whole number from 1 to the Events page's limit, with the Filters panel's names and
    /// messages (#232). The skipped occurrence keys belong to the API and are not checked here.
    /// </summary>
    public static string? Validate(SeriesEntity series)
    {
        var error = FieldRules.Name(series.Name, out var name);
        series.Name = name;
        series.Filters ??= new SeriesFilters();
        series.Filters.GameIds = series.Filters.GameIds?.Distinct().ToList() ?? [];
        series.Filters.ThemeIds = series.Filters.ThemeIds?.Distinct().ToList() ?? [];
        series.Filters.HolidayIds = series.Filters.HolidayIds?.Distinct().ToList() ?? [];
        if (error is not null) return error;

        var schedule = series.Schedule;
        if (schedule is null || schedule.First == default) return StartRequiredMessage;
        if (schedule.First.Year is < FirstYear or > LastYear) return StartRangeMessage;
        if (schedule.Rule is null) return RuleRequiredMessage;
        if (schedule.Rule.Validate() is { } rule) return rule;
        if (schedule.End is { } end && end <= schedule.First) return EndMessage;
        if (schedule.End is { Year: < FirstYear or > LastYear }) return EndRangeMessage;
        if (series.SlotCount is < 1 or > MaxSlots) return SlotCountMessage;
        return NumberFilters(series.Filters);
    }

    // Avoid recent, players tonight and longest duration: each off, or 1 to the limit the Events page allows.
    private static string? NumberFilters(SeriesFilters filters) =>
        ActivityValidator.InRangeFromOne(filters.AvoidRecent, "Avoid recent", SeriesFilters.MaxAvoidRecent)
        ?? ActivityValidator.InRangeFromOne(filters.PlayersTonight, "Players tonight", ActivityValidator.MaxPlayerCount)
        ?? ActivityValidator.InRangeFromOne(filters.LongestDuration, "Longest duration", ActivityValidator.MaxDurationMinutes);
}

internal static class EventMetricsValidator
{
    public const int MaxCount = 1_000_000;
    public const decimal MaxAmount = 1_000_000_000m;

    /// <summary>
    /// One rule per metric, in field order; the first failure wins. Every field is optional and
    /// there is no cross-check between attendees, new and returning (decided in #123).
    /// </summary>
    public static string? Validate(EventMetricsEntity metrics) =>
        FieldRules.Count(metrics.Attendees, "Attendees", MaxCount)
        ?? FieldRules.Count(metrics.NewAttendees, "New attendees", MaxCount)
        ?? FieldRules.Count(metrics.ReturningAttendees, "Returning attendees", MaxCount)
        ?? FieldRules.Money(metrics.AmountSpent, "Amount spent", MaxAmount);
}
