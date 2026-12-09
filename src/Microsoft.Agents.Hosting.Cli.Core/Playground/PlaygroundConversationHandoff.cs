using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Microsoft.Agents.Hosting.Cli.Core.Playground;

/// <summary>Validates and encodes the single-line hosted Direct Line handoff that the native playground reads once.</summary>
public static class PlaygroundConversationHandoff
{
    public const int PayloadVersion = 1;
    public const string PayloadKind = "conversationToken";
    public const int MaxPayloadBytes = 8192;
    public const int MaxTokenLength = 4096;
    public const int MaxConversationIdLength = 256;
    public const int MinExpiresInSeconds = 60;
    public const int MaxExpiresInSeconds = 86400;
    public const string DirectLineEndpoint = "https://directline.botframework.com";

    private static readonly Regex UserIdPattern = new(@"^dl_[A-Za-z0-9._-]{1,128}\z", RegexOptions.CultureInvariant);

    /// <summary>Throws the safe launch failure when the conversation cannot be handed off exactly.</summary>
    public static void Validate(PlaygroundConnection.Conversation conversation, DateTimeOffset nowUtc) =>
        _ = Encode(conversation, nowUtc);

    /// <summary>Returns the exact UTF-8 JSON object and terminating newline for one handoff.</summary>
    public static byte[] Encode(PlaygroundConnection.Conversation conversation, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        var session = conversation.Session;
        var userId = conversation.UserId ?? string.Empty;
        var expiresInSeconds = session is null
            ? 0
            : RemainingExpiresInSeconds(session.ExpiresInSeconds, conversation.IssuedAtUtc, nowUtc);
        if (session is null ||
            !IsSafeText(session.Token, MaxTokenLength) ||
            !IsSafeText(session.ConversationId, MaxConversationIdLength) ||
            !UserIdPattern.IsMatch(userId) ||
            session.ExpiresInSeconds is < MinExpiresInSeconds or > MaxExpiresInSeconds ||
            expiresInSeconds < MinExpiresInSeconds ||
            !IsDirectLineEndpoint(session.Endpoint))
        {
            throw Invalid();
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(new Payload(
            PayloadVersion,
            PayloadKind,
            session.Token,
            session.ConversationId,
            userId,
            session.Endpoint,
            expiresInSeconds));
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        if (line.Length > MaxPayloadBytes)
        {
            throw Invalid();
        }

        return line;
    }

    private static bool IsSafeText(string? value, int maxLength) =>
        !string.IsNullOrEmpty(value) &&
        value.Length <= maxLength &&
        !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character));

    private static int RemainingExpiresInSeconds(
        int expiresInSeconds,
        DateTimeOffset issuedAtUtc,
        DateTimeOffset nowUtc)
    {
        var elapsedSeconds = Math.Ceiling(Math.Max(0, (nowUtc - issuedAtUtc).TotalSeconds));
        if (elapsedSeconds > expiresInSeconds - MinExpiresInSeconds)
        {
            return 0;
        }

        return expiresInSeconds - (int)elapsedSeconds;
    }

    private static bool IsDirectLineEndpoint(string? endpoint) =>
        endpoint is not null &&
        (string.Equals(endpoint, DirectLineEndpoint, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(endpoint, DirectLineEndpoint + "/", StringComparison.OrdinalIgnoreCase));

    private static PlaygroundLaunchException Invalid() => new(
        PlaygroundLaunchFailureKind.InvalidTarget,
        "The hosted playground conversation could not be handed off safely.",
        "Create a new hosted conversation with the public Direct Line endpoint and try again.");

    private sealed record Payload(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("token")] string Token,
        [property: JsonPropertyName("conversationId")] string ConversationId,
        [property: JsonPropertyName("userId")] string UserId,
        [property: JsonPropertyName("endpoint")] string Endpoint,
        [property: JsonPropertyName("expiresInSeconds")] int ExpiresInSeconds);
}
