using Azure;
using Azure.Data.Tables;
using MW_GC.EventManager.API.Discord;
using static MW_GC.EventManager.Api.Tests.Discord.DiscordIdsForTests;

namespace MW_GC.EventManager.Api.Tests.Discord;

/// <summary>
/// The settings row and the development token store against real Table Storage (#304), skipped unless
/// <c>EM_AZURITE_CONNECTION</c> points at local Azurite (<see cref="AzuriteSupport"/>). Each test uses its own throwaway
/// tables and deletes them, so a developer's stored settings and token are never touched.
/// </summary>
[TestClass]
public sealed class DiscordStoreAzuriteTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task TheSettingsRow_IsCreatedOnce_ThenReplacedOnlyWithItsCurrentETag()
    {
        var connection = AzuriteSupport.Connection();
        var ct = TestContext.CancellationToken;
        var service = new TableServiceClient(connection);
        var table = "DiscordSettingsTest" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var store = new DiscordSettingsStore(service, table);
            TestContext.Flow("read before the first save", true, await store.GetAsync(ct) is null);

            var first = new DiscordSettingsEntity { GuildId = Guild, AutomationEnabled = true };
            TestContext.Flow("first save", true, await store.TryAddAsync(first, ct));
            TestContext.Flow("second create refused", false, await store.TryAddAsync(new DiscordSettingsEntity { GuildId = OtherGuild }, ct));

            var stored = (await store.GetAsync(ct))!;
            TestContext.Flow("stored server id", Guild, stored.GuildId);
            TestContext.Flow("stored Automation", true, stored.AutomationEnabled);
            TestContext.Flow("ETag of the read equals the write's", first.ETag, stored.ETag);

            var stale = new ETag(stored.ETag.ToString());
            TestContext.Flow("update with the current ETag", "Updated",
                (await store.UpdateAsync(new DiscordSettingsEntity { GuildId = OtherGuild }, stored.ETag, ct)).ToString());
            TestContext.Flow("update with the old ETag", "Conflict",
                (await store.UpdateAsync(new DiscordSettingsEntity { GuildId = Guild }, stale, ct)).ToString());
            TestContext.Flow("server id after both", OtherGuild, (await store.GetAsync(ct))!.GuildId);
        }
        finally
        {
            await service.DeleteTableAsync(table, ct);
        }
    }

    [TestMethod]
    public async Task TheTableTokenStore_SetsReadsAndClearsTheToken()
    {
        var connection = AzuriteSupport.Connection();
        var ct = TestContext.CancellationToken;
        var service = new TableServiceClient(connection);
        var table = "DiscordBotTokenTest" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var store = new TableBotTokenStore(service, table);
            TestContext.Flow("set before any save", false, await store.IsSetAsync(ct));
            await store.SetAsync(Token, ct);
            TestContext.Flow("set after a save", true, await store.IsSetAsync(ct));
            TestContext.Flow("read back", Token, await store.GetAsync(ct));
            await store.SetAsync(Token + "2", ct);
            TestContext.Flow("replaced", Token + "2", await store.GetAsync(ct));
            await store.ClearAsync(ct);
            TestContext.Flow("set after clear", false, await store.IsSetAsync(ct));
            await store.ClearAsync(ct);
            TestContext.Flow("a second clear is fine", null, await store.GetAsync(ct));
        }
        finally
        {
            await service.DeleteTableAsync(table, ct);
        }
    }
}
