using Azure.Data.Tables;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    public static IServiceCollection AddDiscord(this IServiceCollection services, string? keyVaultUri, string? environment)
    {
        services.AddSingleton(sp => new DiscordSettingsStore(sp.GetRequiredService<TableServiceClient>()));
        if (string.IsNullOrWhiteSpace(keyVaultUri)
            && string.Equals(environment?.Trim(), "Development", StringComparison.OrdinalIgnoreCase))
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

        services.AddHttpClient<DiscordClient>(http =>
        {
            http.BaseAddress = DiscordClient.BaseAddress;
            http.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddTransient<DiscordConnectionCheck>();
        return services;
    }
}
