using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OrderFlow.Api.Infrastructure.Payments;

/// <summary>
/// Checks the gateway's webhook signature (ADR-004): header <c>t=&lt;unix seconds&gt;,v1=&lt;hex&gt;</c>, where the
/// hex value is HMAC-SHA256 of <c>"&lt;t&gt;.&lt;raw body&gt;"</c> with the shared secret.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "FakePay-Signature";

    public static bool IsValid(string secret, string? header, string body, DateTimeOffset now, TimeSpan tolerance)
    {
        if (!TryParse(header, out var timestamp, out var signatures))
        {
            return false;
        }

        // Too old (or too far in the future): someone may be replaying a captured request.
        if (Math.Abs(now.ToUnixTimeSeconds() - timestamp) > tolerance.TotalSeconds)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}"));
        var valid = false;
        foreach (var candidate in signatures)
        {
            // Constant-time comparison, so response timing reveals nothing about the right signature.
            valid |= candidate.Length == expected.Length && CryptographicOperations.FixedTimeEquals(candidate, expected);
        }

        return valid;
    }

    private static bool TryParse(string? header, out long timestamp, out List<byte[]> signatures)
    {
        timestamp = 0;
        signatures = [];
        if (string.IsNullOrEmpty(header))
        {
            return false;
        }

        var hasTimestamp = false;
        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var (key, value) = (part[..separator], part[(separator + 1)..]);
            if (key == "t")
            {
                hasTimestamp = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp);
            }
            else if (key == "v1" && value.Length == 64)
            {
                try
                {
                    signatures.Add(Convert.FromHexString(value));
                }
                catch (FormatException)
                {
                    // Not hex: ignore this entry.
                }
            }
        }

        return hasTimestamp && signatures.Count > 0;
    }
}
