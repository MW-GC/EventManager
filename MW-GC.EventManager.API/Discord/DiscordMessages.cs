using System.Text.Json.Serialization;
using MW_GC.EventManager.Shared.Models;

namespace MW_GC.EventManager.API.Discord;

/// <summary>A successful call with nothing to read (Discord's 204 to a delete).</summary>
internal sealed class DiscordNoContent
{
    public static readonly DiscordNoContent Instance = new();

    private DiscordNoContent() { }
}

/// <summary>
/// The body of Create Message (<c>POST /channels/{channel.id}/messages</c>), with the fields #305 sends, by the names in
/// Discord's message resource (developers/resources/message, "Create Message", read 2026-12-19): <c>content</c> (up to
/// 2000 characters), <c>nonce</c> (up to 25 characters), <c>enforce_nonce</c> ("If true and nonce is present, it will
/// be checked for uniqueness in the past few minutes. If another message was created by the same author with the same
/// nonce, that message will be returned and no new message will be created."), <c>allowed_mentions</c> and
/// <c>poll</c>. A field left null is not sent.
/// </summary>
internal sealed record DiscordMessageCreate(
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("enforce_nonce")] bool EnforceNonce,
    [property: JsonPropertyName("allowed_mentions")] DiscordAllowedMentions AllowedMentions,
    [property: JsonPropertyName("poll")] DiscordPollCreate? Poll);

/// <summary>
/// <c>allowed_mentions</c> with an empty <c>parse</c> list: Discord's "completely suppress all mentions" form, so no
/// name in a post can ping a user, a role, @everyone or @here.
/// </summary>
internal sealed record DiscordAllowedMentions([property: JsonPropertyName("parse")] IReadOnlyList<string> Parse)
{
    public static readonly DiscordAllowedMentions None = new([]);
}

/// <summary>
/// The poll create request (developers/resources/poll, "Poll Create Request Object", read 2026-12-19): a question
/// (<c>text</c> up to 300 characters), up to 10 answers (<c>text</c> up to 55 each), <c>duration</c> in hours
/// (Discord's OpenAPI spec: minimum 1, maximum 768, "up to 32 days"), <c>allow_multiselect</c> and <c>layout_type</c>
/// (1, DEFAULT, the only one). A poll cannot be edited once posted.
/// </summary>
internal sealed record DiscordPollCreate(
    [property: JsonPropertyName("question")] DiscordPollMedia Question,
    [property: JsonPropertyName("answers")] IReadOnlyList<DiscordPollAnswerCreate> Answers,
    [property: JsonPropertyName("duration")] int Duration,
    [property: JsonPropertyName("allow_multiselect")] bool AllowMultiselect,
    [property: JsonPropertyName("layout_type")] int LayoutType)
{
    /// <summary>The DEFAULT layout.</summary>
    public const int DefaultLayout = 1;
}

internal sealed record DiscordPollMedia([property: JsonPropertyName("text")] string Text);

internal sealed record DiscordPollAnswerCreate([property: JsonPropertyName("poll_media")] DiscordPollMedia PollMedia);

/// <summary>The parts of Discord's message object #305 reads: its id, its channel, and the poll's answer ids.</summary>
internal sealed record DiscordMessage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("channel_id")] string? ChannelId,
    [property: JsonPropertyName("poll")] DiscordPollRead? Poll);

internal sealed record DiscordPollRead([property: JsonPropertyName("answers")] IReadOnlyList<DiscordPollAnswerRead>? Answers)
{
    /// <summary>When the poll ends (#306). Discord marks it nullable for polls that never end; all polls end today.</summary>
    [JsonPropertyName("expiry")]
    public DateTimeOffset? Expiry { get; init; }

    /// <summary>The counts (#306); absent means unknown, not zero. Polls that have ended always carry them.</summary>
    [JsonPropertyName("results")]
    public DiscordPollResults? Results { get; init; }
}

/// <summary>
/// The poll results object (developers/resources/poll, "Poll Results Object", read 2026-12-20): <c>is_finalized</c> is
/// true once Discord's final tally after the end is done; an answer with no entry in <c>answer_counts</c> has no votes.
/// </summary>
internal sealed record DiscordPollResults(
    [property: JsonPropertyName("is_finalized")] bool IsFinalized,
    [property: JsonPropertyName("answer_counts")] IReadOnlyList<DiscordPollAnswerCount>? AnswerCounts);

/// <summary>One answer's votes: <c>id</c> is the answer's <c>answer_id</c>.</summary>
internal sealed record DiscordPollAnswerCount(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("count")] int Count);

/// <summary>A posted poll answer: Discord's <c>answer_id</c> (sent only in responses) and its text.</summary>
internal sealed record DiscordPollAnswerRead(
    [property: JsonPropertyName("answer_id")] int AnswerId,
    [property: JsonPropertyName("poll_media")] DiscordPollMedia? PollMedia);

internal sealed partial class DiscordClient
{
    /// <summary>
    /// <c>POST /channels/{channel.id}/messages</c>: posts <paramref name="message"/> (#305). The bot needs View Channel
    /// and Send Messages there, and Send Polls for a poll. A 400 is <see cref="DiscordFailure.BadPayload"/>.
    /// </summary>
    public Task<DiscordResult<DiscordMessage>> CreateMessageAsync(string channelId, DiscordMessageCreate message, string what, CancellationToken ct) =>
        DiscordIds.IsSnowflake(channelId)
            ? SendAsync<DiscordMessage>(HttpMethod.Post, $"channels/{channelId}/messages", message, what, ct)
            : Task.FromResult(DiscordResult<DiscordMessage>.Failed(DiscordFailure.NotFound, $"The channel for the {what} is not a Discord id."));

    /// <summary>
    /// <c>DELETE /channels/{channel.id}/messages/{message.id}</c>: deletes a message the bot posted (Discord answers 204;
    /// deleting its own message needs no extra permission). A message already gone is <see cref="DiscordFailure.NotFound"/>.
    /// </summary>
    public Task<DiscordResult<DiscordNoContent>> DeleteMessageAsync(string channelId, string messageId, string what, CancellationToken ct) =>
        DiscordIds.IsSnowflake(channelId) && DiscordIds.IsSnowflake(messageId)
            ? SendAsync<DiscordNoContent>(HttpMethod.Delete, $"channels/{channelId}/messages/{messageId}", null, what, ct)
            : Task.FromResult(DiscordResult<DiscordNoContent>.Failed(DiscordFailure.NotFound, $"The {what} is not a Discord id."));

    /// <summary>
    /// <c>GET /channels/{channel.id}/messages/{message.id}</c> (#306): one message, a poll's expiry and results with it.
    /// In a server channel the bot needs View Channel and Read Message History there.
    /// </summary>
    public Task<DiscordResult<DiscordMessage>> GetMessageAsync(string channelId, string messageId, string what, CancellationToken ct) =>
        DiscordIds.IsSnowflake(channelId) && DiscordIds.IsSnowflake(messageId)
            ? SendAsync<DiscordMessage>(HttpMethod.Get, $"channels/{channelId}/messages/{messageId}", null, what, ct)
            : Task.FromResult(DiscordResult<DiscordMessage>.Failed(DiscordFailure.NotFound, $"The {what} is not a Discord id."));

    /// <summary>
    /// <c>POST /channels/{channel.id}/polls/{message.id}/expire</c> (#306): ends the bot's own poll at once and returns
    /// the message. A bot cannot end another user's poll.
    /// </summary>
    public Task<DiscordResult<DiscordMessage>> ExpirePollAsync(string channelId, string messageId, CancellationToken ct) =>
        DiscordIds.IsSnowflake(channelId) && DiscordIds.IsSnowflake(messageId)
            ? SendAsync<DiscordMessage>(HttpMethod.Post, $"channels/{channelId}/polls/{messageId}/expire", null, "vote", ct)
            : Task.FromResult(DiscordResult<DiscordMessage>.Failed(DiscordFailure.NotFound, "The vote is not a Discord id."));
}
