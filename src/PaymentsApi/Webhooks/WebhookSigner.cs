using System.Security.Cryptography;
using System.Text;

namespace PaymentsApi.Webhooks;

public enum SignatureCheck { Valid, Malformed, Mismatch, Stale }

/// <summary>
/// Header format: <c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256&gt;</c>, signed over "{t}.{raw body}".
/// The timestamp is part of the signed data, so it cannot be changed to replay an old message.
/// </summary>
public static class WebhookSigner
{
    public const string HeaderName = "X-Signature";

    public static string Sign(string secret, long timestamp, string body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"{timestamp}.{body}")));

    public static string BuildHeader(string secret, long timestamp, string body) =>
        $"t={timestamp},v1={Sign(secret, timestamp, body)}";

    public static SignatureCheck Verify(string? header, string body, string secret, DateTimeOffset now, TimeSpan tolerance)
    {
        if (string.IsNullOrWhiteSpace(header)) return SignatureCheck.Malformed;

        long? timestamp = null;
        string? signature = null;
        foreach (var part in header.Split(','))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2) return SignatureCheck.Malformed;
            if (pair[0].Trim() == "t" && long.TryParse(pair[1], out var t)) timestamp = t;
            else if (pair[0].Trim() == "v1") signature = pair[1].Trim();
        }
        if (timestamp is null || signature is null) return SignatureCheck.Malformed;

        var expected = Encoding.ASCII.GetBytes(Sign(secret, timestamp.Value, body));
        var actual = Encoding.ASCII.GetBytes(signature.ToLowerInvariant());
        // Constant-time comparison: the time taken does not reveal how many leading characters matched.
        if (!CryptographicOperations.FixedTimeEquals(expected, actual)) return SignatureCheck.Mismatch;

        var age = now - DateTimeOffset.FromUnixTimeSeconds(timestamp.Value);
        return age.Duration() > tolerance ? SignatureCheck.Stale : SignatureCheck.Valid;
    }
}
