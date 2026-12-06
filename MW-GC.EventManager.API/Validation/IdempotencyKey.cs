using Microsoft.AspNetCore.Http;

namespace MW_GC.EventManager.API.Validation;

/// <summary>
/// The <c>Idempotency-Key</c> header of a create (<c>POST /api/events</c>, where it is optional, and
/// <c>POST /api/series</c>, where it is required): one non-empty GUID in D format, which becomes the new
/// row's id. See <c>docs/idempotent-event-creates.md</c>.
/// </summary>
internal static class IdempotencyKey
{
    public const string Header = "Idempotency-Key";

    /// <summary>The 400 answer to a key that is missing where it is required, or sent but not valid.</summary>
    public const string Message = "Idempotency-Key must be a non-empty GUID in D format.";

    /// <summary>Whether the request sends the header at all, valid or not.</summary>
    public static bool IsSent(HttpRequest req) => req.Headers.ContainsKey(Header);

    /// <summary>
    /// The key the request sends: true only for exactly one value that is a GUID in D format and not
    /// <see cref="Guid.Empty"/>. False when the header is missing, repeated, or anything else.
    /// </summary>
    public static bool TryRead(HttpRequest req, out Guid key)
    {
        key = Guid.Empty;
        return req.Headers.TryGetValue(Header, out var keys)
            && keys.Count == 1 && Guid.TryParseExact(keys[0], "D", out key) && key != Guid.Empty;
    }
}
