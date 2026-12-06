using Azure;
using Azure.Data.Tables;
using Azure.Security.KeyVault.Secrets;
using Microsoft.Extensions.Logging;

namespace MW_GC.EventManager.API.Discord;

/// <summary>
/// Where the Discord bot token lives (#304). Write-only from the outside: only <see cref="DiscordClient"/> reads it,
/// to put it in the Authorization header. No implementation logs the token or puts it in an exception message.
/// </summary>
public interface IBotTokenStore
{
    /// <summary>The token, or null when none is stored.</summary>
    Task<string?> GetAsync(CancellationToken ct);

    Task SetAsync(string token, CancellationToken ct);

    /// <summary>Removes the token. Clearing when none is stored is not an error.</summary>
    Task ClearAsync(CancellationToken ct);

    Task<bool> IsSetAsync(CancellationToken ct);
}

/// <summary>The rule a bot token must meet before it is stored or sent.</summary>
public static class BotToken
{
    public const int MaxLength = 200;
    public const string EmptyMessage = "Paste the bot token.";
    public const string MalformedMessage =
        "That is not a Discord bot token: a token is one line of letters, digits, dots, dashes and underscores, at most 200 characters.";

    /// <summary>
    /// A token goes into an HTTP header, so it must be one printable line: letters, digits and <c>. - _</c>
    /// (Discord tokens are base64url parts joined by dots). Anything else is refused before it is stored or sent.
    /// </summary>
    public static bool IsWellFormed(string? token) =>
        token is { Length: > 0 and <= MaxLength } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    /// <summary>Null when the token can be stored; otherwise the message, which never contains the token.</summary>
    public static string? Message(string? token) =>
        string.IsNullOrWhiteSpace(token) ? EmptyMessage : IsWellFormed(token.Trim()) ? null : MalformedMessage;
}

/// <summary>
/// The production store: one secret, <c>discord-bot-token</c>, in the Key Vault named by <c>EM_KEYVAULT_URI</c>,
/// reached with the Function App's managed identity (the Key Vault Secrets Officer role, an infra step).
/// Clear deletes the secret; a vault with soft delete keeps it as deleted-but-recoverable, and Key Vault refuses
/// to set a secret under that name (409) until it is recovered, so Set recovers it first and then writes the new value.
/// </summary>
internal sealed class KeyVaultBotTokenStore(SecretClient secrets) : IBotTokenStore
{
    public const string SecretName = "discord-bot-token";
    public const string UriVariable = "EM_KEYVAULT_URI";

    public async Task<string?> GetAsync(CancellationToken ct)
    {
        try
        {
            // The latest version (null), through the (name, version, token) overload.
            var secret = await secrets.GetSecretAsync(SecretName, null, ct);
            return string.IsNullOrEmpty(secret.Value.Value) ? null : secret.Value.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> IsSetAsync(CancellationToken ct) => await GetAsync(ct) is not null;

    public async Task SetAsync(string token, CancellationToken ct)
    {
        try
        {
            await secrets.SetSecretAsync(SecretName, token, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 409)
        {
            // The name is held by a deleted secret (an earlier Clear). Recover it, then write over it.
            var recovery = await secrets.StartRecoverDeletedSecretAsync(SecretName, ct);
            await recovery.WaitForCompletionAsync(ct);
            await secrets.SetSecretAsync(SecretName, token, ct);
        }
    }

    public async Task ClearAsync(CancellationToken ct)
    {
        try
        {
            var deletion = await secrets.StartDeleteSecretAsync(SecretName, ct);
            await deletion.WaitForCompletionAsync(ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Nothing stored: already clear.
        }
    }
}

/// <summary>
/// The store when no usable Key Vault is configured outside Development: <c>EM_KEYVAULT_URI</c> is missing, or is not
/// an https address. It fails closed: it never writes a token anywhere, so saving one is refused (the route answers
/// 500), and it reads as no token stored. It logs <see cref="Error"/> once, when the app first uses it.
/// </summary>
internal sealed class UnconfiguredBotTokenStore : IBotTokenStore
{
    public const string Error =
        "The Discord bot token cannot be stored: EM_KEYVAULT_URI is not set to the Key Vault's https address, and outside " +
        "the Development environment the token is never kept in Table Storage. Set EM_KEYVAULT_URI on the Function App.";

    public UnconfiguredBotTokenStore(ILogger<UnconfiguredBotTokenStore> logger) => logger.LogError(Error);

    public Task<string?> GetAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<bool> IsSetAsync(CancellationToken ct) => Task.FromResult(false);

    public Task SetAsync(string token, CancellationToken ct) => throw new InvalidOperationException(Error);

    public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// The development store: one row of its own table (<c>DiscordBotToken</c>), apart from the settings row, used when
/// <c>EM_KEYVAULT_URI</c> is not set in the Development environment (a local stack, where <c>func start</c> sets
/// <c>AZURE_FUNCTIONS_ENVIRONMENT</c> to Development, and tests). It keeps the token as plain text in Table Storage, so
/// it is for development only. The app creates it once, the first time a Discord route runs, and it then logs
/// <see cref="Warning"/>: a line logged while the Functions worker starts does not reach the host's log (seen on a
/// local stack), while a line logged during a request does.
/// </summary>
internal sealed class TableBotTokenStore : IBotTokenStore
{
    public const string Table = "DiscordBotToken";
    public const string Partition = "Discord";
    public const string Row = "discord-bot-token";
    public const string TokenProperty = "Token";

    public const string Warning =
        "The Discord bot token is kept in plain text in the DiscordBotToken table, because EM_KEYVAULT_URI is not set. " +
        "This is for local development only; set EM_KEYVAULT_URI to keep the token in Key Vault.";

    private readonly TableClient _table;

    public TableBotTokenStore(TableServiceClient serviceClient, ILogger<TableBotTokenStore> logger) : this(serviceClient, Table) =>
        logger.LogWarning(Warning);

    /// <summary>For the Azurite tests: the same store over a throwaway table, so a developer's stored token is never touched.</summary>
    internal TableBotTokenStore(TableServiceClient serviceClient, string table)
    {
        _table = serviceClient.GetTableClient(table);
        _table.CreateIfNotExists();
    }

    public async Task<string?> GetAsync(CancellationToken ct)
    {
        try
        {
            var row = await _table.GetEntityAsync<TableEntity>(Partition, Row, cancellationToken: ct);
            return row.Value.GetString(TokenProperty) is { Length: > 0 } token ? token : null;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    public async Task<bool> IsSetAsync(CancellationToken ct) => await GetAsync(ct) is not null;

    public Task SetAsync(string token, CancellationToken ct) =>
        _table.UpsertEntityAsync(new TableEntity(Partition, Row) { [TokenProperty] = token }, TableUpdateMode.Replace, ct);

    public async Task ClearAsync(CancellationToken ct)
    {
        try
        {
            await _table.DeleteEntityAsync(Partition, Row, ETag.All, ct);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Nothing stored: already clear.
        }
    }
}
