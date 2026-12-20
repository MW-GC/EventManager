using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>
/// The Discord permission bits the bot needs, by the names and values of the permissions topic of Discord's docs
/// (https://docs.discord.com/developers/topics/permissions, read 2026-12-06).
/// </summary>
internal static class DiscordPermissionBits
{
    /// <summary><c>ADMINISTRATOR</c>, <c>0x8</c> (1 &lt;&lt; 3): every permission, channel overwrites bypassed.</summary>
    public const ulong Administrator = 1UL << 3;

    /// <summary><c>VIEW_CHANNEL</c>, <c>0x400</c> (1 &lt;&lt; 10).</summary>
    public const ulong ViewChannel = 1UL << 10;

    /// <summary><c>SEND_MESSAGES</c>, <c>0x800</c> (1 &lt;&lt; 11).</summary>
    public const ulong SendMessages = 1UL << 11;

    /// <summary><c>EMBED_LINKS</c>, <c>0x4000</c> (1 &lt;&lt; 14).</summary>
    public const ulong EmbedLinks = 1UL << 14;

    /// <summary><c>READ_MESSAGE_HISTORY</c>, <c>0x10000</c> (1 &lt;&lt; 16): Get Channel Message needs it (#306).</summary>
    public const ulong ReadMessageHistory = 1UL << 16;

    /// <summary><c>MANAGE_EVENTS</c>, <c>0x200000000</c> (1 &lt;&lt; 33): edit and delete scheduled events made by anyone.</summary>
    public const ulong ManageEvents = 1UL << 33;

    /// <summary><c>SEND_POLLS</c>, <c>0x2000000000000</c> (1 &lt;&lt; 49).</summary>
    public const ulong SendPolls = 1UL << 49;

    /// <summary>What the bot needs in each of the two channels, in the order the check names them.</summary>
    public static readonly (string Name, ulong Bit)[] Channel =
    [
        ("View Channel", ViewChannel), ("Send Messages", SendMessages), ("Send Polls", SendPolls), ("Embed Links", EmbedLinks),
    ];

    /// <summary>
    /// What the bot needs in the poll channel: the above, and Read Message History to read the vote's results when it
    /// closes the vote (#306; Get Channel Message needs View Channel and Read Message History).
    /// </summary>
    public static readonly (string Name, ulong Bit)[] PollChannel = [.. Channel, ("Read Message History", ReadMessageHistory)];

    /// <summary>What the bot needs on the server.</summary>
    public static readonly (string Name, ulong Bit)[] Guild = [("Manage Events", ManageEvents)];

    /// <summary>The names of the needed permissions a bit set lacks, in order. Administrator lacks none.</summary>
    public static List<string> Missing(ulong granted, (string Name, ulong Bit)[] needed) =>
        (granted & Administrator) != 0 ? [] : needed.Where(p => (granted & p.Bit) == 0).Select(p => p.Name).ToList();
}

/// <summary>
/// The connection check behind <c>POST /api/discord/check</c> (#304): named steps in a fixed order, each OK, failed
/// or not checked, with a plain message. A step that needs what an earlier one did not get (no token, a rejected
/// token, an empty id) is not checked and says why. Permissions are read from Discord's own computed answers
/// (Get Guild Member Permissions and Get Channel Member Permissions for the bot user), never worked out here from
/// roles and overwrites; when Discord gives no usable answer the step says the permissions could not be verified.
/// </summary>
internal sealed class DiscordConnectionCheck(DiscordClient discord, IBotTokenStore tokens)
{
    public const string TokenPresent = "Token present";
    public const string TokenAccepted = "Token accepted";
    public const string GuildReachable = "Server reachable";
    public const string AnnouncementReachable = "Announcement channel reachable";
    public const string PollReachable = "Poll channel reachable";
    public const string GuildPermissions = "Server permissions";
    public const string AnnouncementPermissions = "Announcement channel permissions";
    public const string PollPermissions = "Poll channel permissions";

    public async Task<List<DiscordCheckStep>> RunAsync(DiscordSettings settings, CancellationToken ct)
    {
        var steps = new List<DiscordCheckStep>();

        var present = await TokenPresentAsync(ct);
        steps.Add(present);
        DiscordUser? bot = null;
        if (present.Outcome == DiscordCheckOutcome.Ok)
        {
            var user = await discord.GetCurrentUserAsync(ct);
            bot = user.Value;
            steps.Add(user.Ok ? Ok(TokenAccepted, $"Signed in as {user.Value!.Username}.") : Failed(TokenAccepted, user.Message));
        }
        else
        {
            steps.Add(NotChecked(TokenAccepted, "No usable token."));
        }

        var guild = await Reach(steps, GuildReachable, bot, settings.GuildId, DiscordIds.GuildLabel,
            id => discord.GetGuildAsync(id, ct), g => $"Found the server {g.Name}.");
        var announcement = await ReachChannel(steps, AnnouncementReachable, bot, settings.AnnouncementChannelId,
            DiscordIds.AnnouncementChannelLabel, settings.GuildId, ct);
        var poll = await ReachChannel(steps, PollReachable, bot, settings.PollChannelId, DiscordIds.PollChannelLabel, settings.GuildId, ct);

        steps.Add(await Permissions(GuildPermissions, bot, guild is not null, DiscordPermissionBits.Guild,
            () => discord.GetGuildPermissionsAsync(settings.GuildId, bot!.Id, ct), "server"));
        steps.Add(await Permissions(AnnouncementPermissions, bot, announcement is not null, DiscordPermissionBits.Channel,
            () => discord.GetChannelPermissionsAsync(settings.AnnouncementChannelId, bot!.Id, ct), "announcement channel"));
        steps.Add(await Permissions(PollPermissions, bot, poll is not null, DiscordPermissionBits.PollChannel,
            () => discord.GetChannelPermissionsAsync(settings.PollChannelId, bot!.Id, ct), "poll channel"));
        return steps;
    }

    private async Task<DiscordCheckStep> TokenPresentAsync(CancellationToken ct)
    {
        try
        {
            return await tokens.IsSetAsync(ct)
                ? Ok(TokenPresent, "A bot token is stored.")
                : Failed(TokenPresent, "No bot token is stored. Paste it on this page and save it.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The store's exception text is dropped on purpose: it is not ours to show.
            return Failed(TokenPresent, "The bot token could not be read from its store. Try again shortly.");
        }
    }

    private static async Task<T?> Reach<T>(List<DiscordCheckStep> steps, string name, DiscordUser? bot, string id, string label,
        Func<string, Task<DiscordResult<T>>> read, Func<T, string> found) where T : class
    {
        if (bot is null)
        {
            steps.Add(NotChecked(name, "Needs an accepted token."));
            return null;
        }
        if (string.IsNullOrEmpty(id))
        {
            steps.Add(NotChecked(name, $"No {label.ToLowerInvariant()} is saved."));
            return null;
        }
        var result = await read(id);
        steps.Add(result.Ok ? Ok(name, found(result.Value!)) : Failed(name, result.Message));
        return result.Value;
    }

    // A channel is reachable only when it belongs to the saved server: the bot may see channels of other servers too.
    private async Task<DiscordChannel?> ReachChannel(List<DiscordCheckStep> steps, string name, DiscordUser? bot, string id,
        string label, string guildId, CancellationToken ct)
    {
        var channel = await Reach(steps, name, bot, id, label, i => discord.GetChannelAsync(i, ct), c => $"Found #{c.Name}.");
        // Discord answers 403 for a channel the bot cannot see: name the permission that decides it.
        if (channel is null && steps[^1].Outcome == DiscordCheckOutcome.Failed && steps[^1].Message.Contains("(403)", StringComparison.Ordinal))
            steps[^1] = Failed(name, "The bot cannot see this channel (403). It needs View Channel there, and it must be in the server.");
        if (channel is null || channel.GuildId == guildId) return channel;
        steps[^1] = Failed(name, string.IsNullOrEmpty(guildId)
            ? $"Found #{channel.Name}, but no server id is saved to check it against."
            : $"#{channel.Name} belongs to another server, not the saved one.");
        return null;
    }

    private static async Task<DiscordCheckStep> Permissions(string name, DiscordUser? bot, bool reached,
        (string Name, ulong Bit)[] needed, Func<Task<DiscordResult<DiscordPermissions>>> read, string where)
    {
        var list = string.Join(", ", needed.Select(p => p.Name));
        if (bot is null || !reached) return NotChecked(name, $"Needs the {where} to be reachable first. Needed: {list}.");

        var result = await read();
        if (!result.Ok)
        {
            return result.Failure is DiscordFailure.TokenRejected or DiscordFailure.TokenMissing or DiscordFailure.TokenUnavailable
                    or DiscordFailure.Transient or DiscordFailure.RateLimited
                ? Failed(name, result.Message)
                : NotChecked(name, $"Could not be verified: {result.Message} Check by hand that the bot has: {list}.");
        }

        var missing = DiscordPermissionBits.Missing(result.Value!.Bits, needed);
        return missing.Count == 0
            ? Ok(name, $"The bot has {list}.")
            : Failed(name, $"The bot is missing: {string.Join(", ", missing)}.");
    }

    private static DiscordCheckStep Ok(string name, string message) => new(name, DiscordCheckOutcome.Ok, message);

    private static DiscordCheckStep Failed(string name, string message) => new(name, DiscordCheckOutcome.Failed, message);

    private static DiscordCheckStep NotChecked(string name, string message) => new(name, DiscordCheckOutcome.NotChecked, message);
}
