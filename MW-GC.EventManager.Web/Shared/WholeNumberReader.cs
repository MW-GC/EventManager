using System.Globalization;

namespace MW_GC.EventManager.Web.Shared;

/// <summary>
/// The one reader of typed whole numbers (#287.1, #225.3): the Activity fields (PlayersDurationFields) and every
/// Filter box (players tonight, longest duration, avoid recent) read their text through it, as the API reads an
/// int: trimmed, an optional sign, invariant digits. Empty or blank text is not set and reads as null.
/// </summary>
internal static class WholeNumberReader
{
    /// <summary>True when <paramref name="text"/> is empty (value null) or a whole number; false for anything else.</summary>
    public static bool TryRead(string text, out int? value)
    {
        value = null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return true;
        if (!int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return false;
        value = number;
        return true;
    }

    /// <summary>True when <paramref name="text"/> is empty (value null) or a whole number from 1 to <paramref name="max"/>.</summary>
    public static bool TryReadInRange(string text, int max, out int? value)
    {
        if (!TryRead(text, out value)) return false;
        if (value is null || (value >= 1 && value <= max)) return true;
        value = null;
        return false;
    }
}
