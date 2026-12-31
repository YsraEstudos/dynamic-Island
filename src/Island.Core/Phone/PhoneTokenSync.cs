using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Island.Core.Phone;

/// <summary>
/// Token-sync contract with the Android app. The phone publishes <c>{"v":1,"token":"..."}</c> to a topic derived
/// from the Firebase project id as soon as it gets an FCM token, so the island learns a reinstalled or rotated
/// token by itself instead of needing it pasted into the settings by hand.
/// <para>
/// The topic is stable across app reinstallations (it never depends on the token), and the project id is the
/// shared secret: it comes from google-services.json on the phone and from the FCM service account here, and
/// neither file is in the repository.
/// </para>
/// </summary>
public static class PhoneTokenSync
{
    /// <summary>Domain separation prefix, shared with the Android app. Never change it alone: the phone would stop matching.</summary>
    public const string TopicSalt = "dynamic-island-token-v1:";

    /// <summary>Longest payload accepted, so a hostile ntfy message cannot grow memory without bound.</summary>
    private const int MaxJsonLength = 4 * 1024;

    /// <summary>FCM registration tokens are ~150-200 chars today; anything far longer is not one.</summary>
    private const int MaxTokenLength = 512;

    /// <summary>
    /// The topic the phone publishes its token to: "di-token-" followed by the first 32 lowercase hex characters
    /// of SHA-256(<see cref="TopicSalt"/> + project id).
    /// </summary>
    public static string TopicFor(string projectId)
    {
        ArgumentNullException.ThrowIfNull(projectId);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(TopicSalt + projectId.Trim()));
        return "di-token-" + Convert.ToHexStringLower(hash)[..32];
    }

    /// <summary>Parses the payload itself (the JSON string carried inside the ntfy "message" field). Never throws.</summary>
    public static bool TryParse(string? payload, [NotNullWhen(true)] out string? token)
        => TryParse(payload, out token, out _);

    /// <summary>Parses the payload along with its optional epoch-ms timestamp (<c>ts</c>). Never throws.</summary>
    public static bool TryParse(string? payload, [NotNullWhen(true)] out string? token, out DateTimeOffset? timestamp)
    {
        token = null;
        timestamp = null;
        if (string.IsNullOrWhiteSpace(payload) || payload.Length > MaxJsonLength) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("token", out JsonElement value) || value.ValueKind != JsonValueKind.String) return false;

            string? candidate = value.GetString()?.Trim();
            if (!IsPlausibleToken(candidate)) return false;

            if (root.TryGetProperty("ts", out JsonElement tsValue) && tsValue.ValueKind == JsonValueKind.Number
                && tsValue.TryGetInt64(out long tsMs) && tsMs >= 0 && tsMs <= 4_102_444_800_000L)
            {
                try { timestamp = DateTimeOffset.FromUnixTimeMilliseconds(tsMs); }
                catch (ArgumentOutOfRangeException) { }
            }

            token = candidate!;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses one line of the ntfy <c>/json</c> stream. Only "message" events can carry a token; "open",
    /// "keepalive" and "poll_request" lines are ignored. Never throws.
    /// </summary>
    public static bool TryParseNtfyLine(string? line, [NotNullWhen(true)] out string? token)
        => TryParseNtfyLine(line, out token, out _);

    /// <summary>Parses an ntfy message line along with the payload <c>ts</c> or ntfy envelope <c>time</c>. Never throws.</summary>
    public static bool TryParseNtfyLine(string? line, [NotNullWhen(true)] out string? token, out DateTimeOffset? timestamp)
    {
        token = null;
        timestamp = null;
        if (string.IsNullOrWhiteSpace(line) || line.Length > MaxJsonLength * 2) return false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("event", out JsonElement kind) && kind.ValueKind == JsonValueKind.String
                && !string.Equals(kind.GetString(), "message", StringComparison.Ordinal))
            {
                return false;
            }

            if (!(root.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String
                  && TryParse(message.GetString(), out token, out timestamp)))
            {
                return false;
            }

            if (timestamp is null && root.TryGetProperty("time", out JsonElement timeProp)
                && timeProp.ValueKind == JsonValueKind.Number && timeProp.TryGetInt64(out long unixSeconds)
                && unixSeconds >= 0 && unixSeconds <= 4_102_444_800L)
            {
                try { timestamp = DateTimeOffset.FromUnixTimeSeconds(unixSeconds); }
                catch (ArgumentOutOfRangeException) { }
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>FCM tokens are base64-url-ish: letters, digits and <c>- _ : .</c>. Rejects garbage before it reaches the sender.</summary>
    private static bool IsPlausibleToken([NotNullWhen(true)] string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > MaxTokenLength || candidate.Length < 20) return false;

        foreach (char c in candidate)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or ':' or '.')) return false;
        }
        return true;
    }
}
