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
    /// <summary>
    /// The token store is chosen by <paramref name="keyVaultUri"/> (the <c>EM_KEYVAULT_URI</c> app setting): Key Vault
    /// with the app's managed identity when it is set, otherwise the development table, which logs
    /// <see cref="TableBotTokenStore.Warning"/> once, when it is first created.
    /// </summary>
    public static IServiceCollection AddDiscord(this IServiceCollection services, string? keyVaultUri)
    {
        services.AddSingleton(sp => new DiscordSettingsStore(sp.GetRequiredService<TableServiceClient>()));
        if (string.IsNullOrWhiteSpace(keyVaultUri))
        {
            services.AddSingleton<IBotTokenStore>(sp => new TableBotTokenStore(
                sp.GetRequiredService<TableServiceClient>(), sp.GetRequiredService<ILogger<TableBotTokenStore>>()));
        }
        else
        {
            var vault = new Uri(keyVaultUri.Trim());
            services.AddSingleton<IBotTokenStore>(_ => new KeyVaultBotTokenStore(new SecretClient(vault, new DefaultAzureCredential())));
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
