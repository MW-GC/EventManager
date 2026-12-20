using Azure.Data.Tables;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Services;
using MW_GC.EventManager.Shared.Entities;

namespace MW_GC.EventManager.API.Discord;

/// <summary>
/// The Discord services (#304) <c>Program.cs</c> registers: the settings row, the bot token store, the
/// <see cref="DiscordClient"/> (a typed <see cref="HttpClient"/>) and the connection check.
/// </summary>
internal static class DiscordRegistration
{
    /// <summary>The Functions host's environment setting. <c>func start</c> sets it to <c>Development</c>; Azure does not.</summary>
    public const string EnvironmentVariable = "AZURE_FUNCTIONS_ENVIRONMENT";

    /// <summary>
    /// The token store is chosen by <paramref name="keyVaultUri"/> (the <c>EM_KEYVAULT_URI</c> app setting) and
    /// <paramref name="environment"/> (<see cref="EnvironmentVariable"/>): Key Vault with the app's managed identity when
    /// the setting is an https address. With no setting, the plain-text development table only in the Development
    /// environment (it logs <see cref="TableBotTokenStore.Warning"/> once, when it is first created). Anywhere else, or
    /// with a setting that is not an https address, the store fails closed: it refuses to store a token, so a missing
    /// setting in Azure can never put the token in Table Storage.
    /// </summary>
    public static IServiceCollection AddDiscord(this IServiceCollection services, string? keyVaultUri, string? environment, string? apiBase = null)
    {
        var development = string.Equals(environment?.Trim(), "Development", StringComparison.OrdinalIgnoreCase);
        services.AddSingleton(sp => new DiscordSettingsStore(sp.GetRequiredService<TableServiceClient>()));
        if (string.IsNullOrWhiteSpace(keyVaultUri) && development)
        {
            services.AddSingleton<IBotTokenStore>(sp => new TableBotTokenStore(
                sp.GetRequiredService<TableServiceClient>(), sp.GetRequiredService<ILogger<TableBotTokenStore>>()));
        }
        else if (Uri.TryCreate(keyVaultUri?.Trim(), UriKind.Absolute, out var vault) && vault.Scheme == Uri.UriSchemeHttps)
        {
            services.AddSingleton<IBotTokenStore>(_ => new KeyVaultBotTokenStore(new SecretClient(vault, new DefaultAzureCredential())));
        }
        else
        {
            services.AddSingleton<IBotTokenStore>(sp => new UnconfiguredBotTokenStore(sp.GetRequiredService<ILogger<UnconfiguredBotTokenStore>>()));
        }

        var baseAddress = ApiBase(apiBase, environment);
        services.AddHttpClient<DiscordClient>(http =>
        {
            http.BaseAddress = baseAddress;
            http.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddTransient<DiscordConnectionCheck>();
        // The post (#305): one service for the button's route and the Automation timer.
        services.AddTransient(sp => new DiscordPostService(
            sp.GetRequiredService<TableStore<EventEntity>>(), sp.GetRequiredService<TableStore<DiscordPostEntity>>(),
            sp.GetRequiredService<DiscordSettingsStore>(), sp.GetRequiredService<IBotTokenStore>(), sp.GetRequiredService<DiscordClient>(),
            TimeProvider.System, sp.GetRequiredService<ILogger<DiscordPostService>>()));
        // Closing the vote (#306): one service for the button's route and its timer. Random.Shared breaks ties.
        services.AddTransient(sp => new DiscordVoteService(
            sp.GetRequiredService<TableStore<EventEntity>>(), sp.GetRequiredService<TableStore<DiscordPostEntity>>(),
            sp.GetRequiredService<IBotTokenStore>(), sp.GetRequiredService<DiscordClient>(), TimeProvider.System, Random.Shared,
            sp.GetRequiredService<ILogger<DiscordVoteService>>()));
        return services;
    }

    /// <summary>
    /// The address Discord is called at: <see cref="DiscordClient.BaseAddress"/>, unless <paramref name="apiBase"/>
    /// (<see cref="ApiBaseVariable"/>) is an absolute http(s) address AND the environment is Development (a local run
    /// against a fake Discord). Anywhere else the setting is ignored, so a misconfigured app in Azure can never send the
    /// bot token to another host.
    /// </summary>
    public static Uri ApiBase(string? apiBase, string? environment)
    {
        var development = string.Equals(environment?.Trim(), "Development", StringComparison.OrdinalIgnoreCase);
        if (!development || string.IsNullOrWhiteSpace(apiBase)) return DiscordClient.BaseAddress;
        if (!Uri.TryCreate(apiBase.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return DiscordClient.BaseAddress;
        // A relative path such as "channels/1/messages" keeps the base's path only when the base ends with a slash.
        return uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
    }

    /// <summary>The development-only setting that points the bot at a fake Discord (#305).</summary>
    public const string ApiBaseVariable = "EM_DISCORD_API_BASE";
}
