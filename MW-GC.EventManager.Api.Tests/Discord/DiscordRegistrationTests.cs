using Azure;
using Azure.Data.Tables;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using MW_GC.EventManager.API.Discord;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// <see cref="DiscordRegistration.AddDiscord"/> (#304), the registrations <c>Program.cs</c> uses: which token store
/// <c>EM_KEYVAULT_URI</c> selects, the warning the development store logs, the typed Discord client, and
/// the stored names a rename would move out of reach. Also the Key Vault store over a mocked <see cref="SecretClient"/>.
/// </summary>
[TestClass]
public sealed class DiscordRegistrationTests
{
    // Development unless a test names another environment: the only one where the plain-text table may hold the token.
    private static ServiceProvider Build(string? keyVaultUri, ILoggerProvider? logs = null, string? environment = "Development") =>
        Build(keyVaultUri, logs, environment, out _);

    private static ServiceProvider Build(string? keyVaultUri, ILoggerProvider? logs, string? environment, out Mock<TableServiceClient> service)
    {
        service = new Mock<TableServiceClient>();
        service.Setup(s => s.GetTableClient(It.IsAny<string>())).Returns(new Mock<TableClient>().Object);
        var services = new ServiceCollection().AddSingleton(service.Object);
        services.AddLogging(b => { if (logs is not null) b.AddProvider(logs); });
        return services.AddDiscord(keyVaultUri, environment).BuildServiceProvider();
    }

    [TestMethod]
    public void WithoutAKeyVaultUri_TheTokenGoesToTheTableStore()
    {
        using var provider = Build(null);

        Assert.IsInstanceOfType<TableBotTokenStore>(provider.GetRequiredService<IBotTokenStore>());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void ABlankKeyVaultUri_IsTheTableStore(string? uri)
    {
        using var provider = Build(uri);

        Assert.IsInstanceOfType<TableBotTokenStore>(provider.GetRequiredService<IBotTokenStore>());
    }

    [TestMethod]
    public void WithAKeyVaultUri_TheTokenGoesToKeyVault_AndNothingWarns()
    {
        var logs = new RecordingLoggerProvider();
        using var provider = Build("https://em-vault.vault.azure.net/", logs);

        Assert.IsInstanceOfType<KeyVaultBotTokenStore>(provider.GetRequiredService<IBotTokenStore>());
        Assert.IsEmpty(logs.Entries.Where(e => e.Level >= LogLevel.Warning).ToList());
    }

    [TestMethod]
    public void TheTableStore_WarnsOnceWhenTheAppFirstUsesIt_NamingTheSetting()
    {
        var logs = new RecordingLoggerProvider();
        using var provider = Build(null, logs);

        provider.GetRequiredService<IBotTokenStore>();
        provider.GetRequiredService<IBotTokenStore>();

        var warning = Assert.ContainsSingle(logs.Entries.Where(e => e.Level == LogLevel.Warning));
        StringAssert.Contains(warning.Message, "EM_KEYVAULT_URI");
        StringAssert.Contains(warning.Message, "local development only");
    }

    [TestMethod]
    [DataRow("Development", DisplayName = "Development")]
    [DataRow("development", DisplayName = "development, any case")]
    public void InDevelopment_WithoutAKeyVaultUri_TheTokenGoesToTheTableStore(string environment)
    {
        using var provider = Build(null, null, environment);

        Assert.IsInstanceOfType<TableBotTokenStore>(provider.GetRequiredService<IBotTokenStore>());
    }

    [TestMethod]
    [DataRow(null, null, DisplayName = "no environment, no Key Vault setting")]
    [DataRow("", "", DisplayName = "empty environment, empty Key Vault setting")]
    [DataRow("Production", null, DisplayName = "Production, no Key Vault setting")]
    [DataRow("Production", "   ", DisplayName = "Production, blank Key Vault setting")]
    [DataRow("Staging", null, DisplayName = "Staging, no Key Vault setting")]
    [DataRow("Production", "em-vault.vault.azure.net", DisplayName = "Production, a Key Vault setting that is not an address")]
    [DataRow("Production", "http://em-vault.vault.azure.net/", DisplayName = "Production, a Key Vault setting that is not https")]
    [DataRow("Development", "not a uri", DisplayName = "Development, a Key Vault setting that is not an address")]
    public async Task NoKeyVaultOutsideDevelopment_OrAnUnusableOne_FailsClosed_AndTheTableIsNeverTouched(string? environment, string? keyVaultUri)
    {
        var logs = new RecordingLoggerProvider();
        using var provider = Build(keyVaultUri, logs, environment, out var service);

        var store = provider.GetRequiredService<IBotTokenStore>();

        Assert.IsNotInstanceOfType<TableBotTokenStore>(store);
        Assert.IsNotInstanceOfType<KeyVaultBotTokenStore>(store);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetAsync(Token, CancellationToken.None));
        Assert.DoesNotContain(Token, refused.Message);
        StringAssert.Contains(refused.Message, "EM_KEYVAULT_URI");
        service.Verify(s => s.GetTableClient(TableBotTokenStore.Table), Times.Never());
        // Nothing was ever stored, so the reads say so, and a clear has nothing to remove.
        Assert.IsNull(await store.GetAsync(CancellationToken.None));
        Assert.IsFalse(await store.IsSetAsync(CancellationToken.None));
        await store.ClearAsync(CancellationToken.None);
        var error = Assert.ContainsSingle(logs.Entries.Where(e => e.Level >= LogLevel.Warning));
        Assert.AreEqual(LogLevel.Error, error.Level);
        StringAssert.Contains(error.Message, "EM_KEYVAULT_URI");
    }

    [TestMethod]
    [DataRow("Production")]
    [DataRow(null)]
    public void OutsideDevelopment_AKeyVaultUri_IsStillKeyVault(string? environment)
    {
        using var provider = Build("https://em-vault.vault.azure.net/", null, environment);

        Assert.IsInstanceOfType<KeyVaultBotTokenStore>(provider.GetRequiredService<IBotTokenStore>());
    }

    [TestMethod]
    public void TheDiscordClient_IsATypedHttpClient_OnTheV10BaseAddress()
    {
        using var provider = Build(null);

        var client = provider.GetRequiredService<DiscordClient>();
        var http = (HttpClient)typeof(DiscordClient).GetField("_http", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(client)!;
        Assert.AreEqual(new Uri("https://discord.com/api/v10/"), http.BaseAddress);
        Assert.IsNotNull(provider.GetRequiredService<DiscordConnectionCheck>());
        Assert.IsNotNull(provider.GetRequiredService<DiscordSettingsStore>());
    }

    [TestMethod]
    public void TheStoredNamesOfTheDiscordData_AreUnchanged()
    {
        var actual = new[]
        {
            DiscordSettingsStore.Table, DiscordSettingsStore.Partition, DiscordSettingsStore.RowId.ToString("D"),
            TableBotTokenStore.Table, TableBotTokenStore.Partition, TableBotTokenStore.Row, TableBotTokenStore.TokenProperty,
            KeyVaultBotTokenStore.SecretName, KeyVaultBotTokenStore.UriVariable,
            // func start sets this to Development on a local stack; an app in Azure without it is not Development.
            DiscordRegistration.EnvironmentVariable,
        };
        CollectionAssert.AreEqual(new[]
        {
            "DiscordSettings", "Discord", "00000000-0000-0000-0000-000000000304",
            "DiscordBotToken", "Discord", "discord-bot-token", "Token",
            "discord-bot-token", "EM_KEYVAULT_URI",
            "AZURE_FUNCTIONS_ENVIRONMENT",
        }, actual);
    }

    [TestMethod]
    public async Task TheKeyVaultStore_ReadsWritesAndDeletesTheOneSecret()
    {
        var secrets = new Mock<SecretClient>();
        secrets.Setup(s => s.GetSecretAsync("discord-bot-token", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(new KeyVaultSecret("discord-bot-token", Token), Mock.Of<Response>()));
        var store = new KeyVaultBotTokenStore(secrets.Object);

        Assert.AreEqual(Token, await store.GetAsync(CancellationToken.None));
        Assert.IsTrue(await store.IsSetAsync(CancellationToken.None));
        await store.SetAsync(Token, CancellationToken.None);
        secrets.Verify(s => s.SetSecretAsync("discord-bot-token", Token, It.IsAny<CancellationToken>()), Times.Once());
    }

    [TestMethod]
    public async Task TheKeyVaultStore_AMissingSecret_IsNotSet()
    {
        var secrets = new Mock<SecretClient>();
        secrets.Setup(s => s.GetSecretAsync("discord-bot-token", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(404, "SecretNotFound"));
        var store = new KeyVaultBotTokenStore(secrets.Object);

        Assert.IsNull(await store.GetAsync(CancellationToken.None));
        Assert.IsFalse(await store.IsSetAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task TheKeyVaultStore_SettingANameHeldByADeletedSecret_RecoversItThenWrites()
    {
        var secrets = new Mock<SecretClient>();
        var calls = new List<string>();
        var sets = 0;
        secrets.Setup(s => s.SetSecretAsync("discord-bot-token", Token, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls.Add("set");
                return ++sets == 1
                    ? throw new RequestFailedException(409, "Secret is currently in a deleted but recoverable state")
                    : Task.FromResult(Response.FromValue(new KeyVaultSecret("discord-bot-token", Token), Mock.Of<Response>()));
            });
        var recovery = new Mock<RecoverDeletedSecretOperation>();
        recovery.Setup(r => r.WaitForCompletionAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Response.FromValue(new SecretProperties("discord-bot-token"), Mock.Of<Response>()));
        secrets.Setup(s => s.StartRecoverDeletedSecretAsync("discord-bot-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { calls.Add("recover"); return recovery.Object; });

        await new KeyVaultBotTokenStore(secrets.Object).SetAsync(Token, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "set", "recover", "set" }, calls);
    }

    [TestMethod]
    public async Task TheKeyVaultStore_ClearingWhenNoSecretIsStored_IsNotAnError()
    {
        var secrets = new Mock<SecretClient>();
        secrets.Setup(s => s.StartDeleteSecretAsync("discord-bot-token", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(404, "SecretNotFound"));

        await new KeyVaultBotTokenStore(secrets.Object).ClearAsync(CancellationToken.None);

        secrets.Verify(s => s.StartDeleteSecretAsync("discord-bot-token", It.IsAny<CancellationToken>()), Times.Once());
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Recorder(Entries);

        public void Dispose() { }

        private sealed class Recorder(List<(LogLevel, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
