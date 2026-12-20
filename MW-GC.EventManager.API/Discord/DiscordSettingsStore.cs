using Azure;
using Azure.Data.Tables;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Entities;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>The one stored row of Discord settings (#304). Never holds the bot token: that has its own store.</summary>
public sealed class DiscordSettingsEntity : EntityBase
{
    public string GuildId { get; set; } = string.Empty;
    public string AnnouncementChannelId { get; set; } = string.Empty;
    public string PollChannelId { get; set; } = string.Empty;
    public bool AutomationEnabled { get; set; }

    /// <summary>Closing votes automatically (#306); a row saved before it reads as off.</summary>
    public bool CloseVoteAutomation { get; set; }

    /// <summary>The settings as the page sees them, with the token's status (never the token).</summary>
    public DiscordSettings ToSettings(DiscordTokenStatus tokenStatus) => new()
    {
        GuildId = GuildId,
        AnnouncementChannelId = AnnouncementChannelId,
        PollChannelId = PollChannelId,
        AutomationEnabled = AutomationEnabled,
        CloseVoteAutomation = CloseVoteAutomation,
        TokenStatus = tokenStatus,
    };

    /// <summary>The row for <paramref name="settings"/>; its <see cref="DiscordSettings.TokenStatus"/> is not stored.</summary>
    public static DiscordSettingsEntity From(DiscordSettings settings) => new()
    {
        Id = DiscordSettingsStore.RowId,
        GuildId = settings.GuildId.Trim(),
        AnnouncementChannelId = settings.AnnouncementChannelId.Trim(),
        PollChannelId = settings.PollChannelId.Trim(),
        AutomationEnabled = settings.AutomationEnabled,
        CloseVoteAutomation = settings.CloseVoteAutomation,
    };
}

/// <summary>
/// The Discord settings row (#304): table <c>DiscordSettings</c>, partition <c>Discord</c>, one row under a fixed id,
/// through the same <see cref="TableStore{TEntity}"/> every other table uses, so writes report the row's ETag and
/// updates are conditional. No row is stored until the first save; a read before that is the defaults.
/// </summary>
internal sealed class DiscordSettingsStore(TableServiceClient serviceClient, string table = DiscordSettingsStore.Table)
{
    public const string Table = "DiscordSettings";
    public const string Partition = "Discord";

    /// <summary>The settings row's key. Changing it moves the stored settings out of reach.</summary>
    public static readonly Guid RowId = Guid.Parse("00000000-0000-0000-0000-000000000304");

    // The table is a parameter only so the Azurite tests can use a throwaway one; the app always uses Table.
    private readonly TableStore<DiscordSettingsEntity> _rows = new(serviceClient, table, Partition);

    /// <summary>The stored row, or null before the first save.</summary>
    public Task<DiscordSettingsEntity?> GetAsync(CancellationToken ct) => _rows.GetAsync(RowId, ct);

    /// <summary>Stores the first row; false when a row is already stored (nothing is written).</summary>
    public Task<bool> TryAddAsync(DiscordSettingsEntity row, CancellationToken ct)
    {
        row.Id = RowId;
        return _rows.TryAddAsync(row, ct);
    }

    /// <summary>Replaces the stored row when its ETag still matches <paramref name="ifMatch"/>.</summary>
    public Task<UpdateOutcome> UpdateAsync(DiscordSettingsEntity row, ETag ifMatch, CancellationToken ct)
    {
        row.Id = RowId;
        return _rows.UpdateAsync(row, ifMatch, ct);
    }
}
