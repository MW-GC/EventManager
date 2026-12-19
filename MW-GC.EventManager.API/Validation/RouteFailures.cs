using Azure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using MW_GC.EventManager.API.Services;

namespace MW_GC.EventManager.API.Validation;

/// <summary>
/// Runs a route and maps a failure that escapes it to a status code with a short, generic body
/// (never a stack trace or exception text). Every failure is logged through <see cref="ILogger"/>,
/// so a storage outage no longer looks the same as bad input.
/// </summary>
internal static class RouteFailures
{
    public const string ConflictMessage = "The request conflicts with the stored data. Reload and try again.";
    public const string TooLargeMessage = "The item is too large to store.";
    public const string UnavailableMessage = "Storage is temporarily unavailable. Try again shortly.";
    public const string UnexpectedMessage = "An unexpected error occurred.";

    // Table Storage reports an oversized entity or property as a 400 with one of these codes.
    private static readonly HashSet<string> TooLargeCodes =
        new(StringComparer.Ordinal) { "EntityTooLarge", "PropertyValueTooLarge", "RequestBodyTooLarge" };

    private enum Failure { Conflict, StoredValueTooLarge, TooLarge, Outage, Unexpected }

    public static Task<IActionResult> RunAsync(
        ILogger logger, string operation, CancellationToken ct, Func<Task<IActionResult>> route) =>
        RunAsync(logger, operation, ct, route, withoutExceptionText: false);

    /// <summary>
    /// <see cref="RunAsync(ILogger, string, CancellationToken, Func{Task{IActionResult}})"/>'s status codes, bodies and
    /// log levels, for routes whose failures may carry a secret (the Discord bot token, #304): the log line names only
    /// the exception's type and storage status, and the exception itself (with its message) is not logged.
    /// </summary>
    public static Task<IActionResult> RunWithoutExceptionTextAsync(
        ILogger logger, string operation, CancellationToken ct, Func<Task<IActionResult>> route) =>
        RunAsync(logger, operation, ct, route, withoutExceptionText: true);

    private static async Task<IActionResult> RunAsync(
        ILogger logger, string operation, CancellationToken ct, Func<Task<IActionResult>> route, bool withoutExceptionText)
    {
        try
        {
            return await route();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller went away; there is nobody to answer and nothing failed on our side.
            throw;
        }
        catch (Exception ex)
        {
            var failure = Classify(ex);
            if (withoutExceptionText)
            {
                var level = failure is Failure.Outage or Failure.Unexpected ? LogLevel.Error : LogLevel.Warning;
                logger.Log(level, "{Operation} failed ({ExceptionType}, status {Status}).",
                    operation, ex.GetType().Name, (ex as RequestFailedException)?.Status);
            }
            else
            {
                Log(logger, operation, ex, failure);
            }
            return failure switch
            {
                // Storage answers a failed If-Match with 412; to the caller that is the same stale-data 409.
                Failure.Conflict => Result(StatusCodes.Status409Conflict, ConflictMessage),
                // Refused before any write; the message names only the property.
                Failure.StoredValueTooLarge => Result(StatusCodes.Status413PayloadTooLarge, ex.Message),
                Failure.TooLarge => Result(StatusCodes.Status413PayloadTooLarge, TooLargeMessage),
                Failure.Outage => Result(StatusCodes.Status503ServiceUnavailable, UnavailableMessage),
                _ => Result(StatusCodes.Status500InternalServerError, UnexpectedMessage),
            };
        }
    }

    private static Failure Classify(Exception ex) => ex switch
    {
        RequestFailedException { Status: StatusCodes.Status409Conflict or StatusCodes.Status412PreconditionFailed } => Failure.Conflict,
        // The row would pass Table Storage's 1 MiB or 252-property limit.
        StoredValueTooLargeException => Failure.StoredValueTooLarge,
        RequestFailedException failed when IsTooLarge(failed) => Failure.TooLarge,
        _ when IsOutage(ex) => Failure.Outage,
        _ => Failure.Unexpected,
    };

    private static void Log(ILogger logger, string operation, Exception ex, Failure failure)
    {
        switch (failure)
        {
            case Failure.Conflict:
                logger.LogWarning(ex, "{Operation} hit a storage conflict ({ErrorCode}).", operation, ((RequestFailedException)ex).ErrorCode);
                break;
            case Failure.StoredValueTooLarge:
                logger.LogWarning(ex, "{Operation} was refused as too large to store ({Property}).", operation, ((StoredValueTooLargeException)ex).Property);
                break;
            case Failure.TooLarge:
                logger.LogWarning(ex, "{Operation} was refused by storage as too large ({ErrorCode}).", operation, ((RequestFailedException)ex).ErrorCode);
                break;
            case Failure.Outage:
                logger.LogError(ex, "{Operation} failed because storage is unavailable.", operation);
                break;
            default:
                logger.LogError(ex, "{Operation} failed unexpectedly.", operation);
                break;
        }
    }

    private static bool IsTooLarge(RequestFailedException ex) =>
        ex.Status == StatusCodes.Status413PayloadTooLarge
        || (ex.ErrorCode is not null && TooLargeCodes.Contains(ex.ErrorCode));

    // A storage-side 5xx, a transport failure (Azure.Core reports one as status 0), or a
    // timeout that is not the request's own cancellation (that case is rethrown above).
    // Azure.Core wraps the attempts in an AggregateException once its retries run out.
    internal static bool IsOutage(Exception ex) => ex switch
    {
        RequestFailedException failed => failed.Status >= StatusCodes.Status500InternalServerError || failed.Status == 0,
        HttpRequestException => true,
        TaskCanceledException => true,
        AggregateException aggregate => aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsOutage),
        _ => false,
    };

    private static ObjectResult Result(int status, string message) => new(message) { StatusCode = status };
}
