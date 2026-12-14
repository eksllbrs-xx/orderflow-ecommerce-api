using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace OrderFlow.FakePay;

/// <summary>FakePay settings, bound from the "FakePay" configuration section.</summary>
public sealed class FakePayOptions
{
    public const string SectionName = "FakePay";

    /// <summary>The merchant's secret API key, sent as <c>Authorization: Bearer …</c>.</summary>
    [Required, MinLength(16)]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Shared secret for signing webhooks (HMAC-SHA256).</summary>
    [Required, MinLength(16)]
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Where payment results are POSTed, e.g. <c>http://api:8080/api/payments/webhook</c>.</summary>
    [Required, Url]
    public string WebhookUrl { get; set; } = string.Empty;

    /// <summary>Base address the customer's browser uses to reach FakePay, for checkout URLs.</summary>
    [Required, Url]
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>Deliver every webhook twice, to prove the receiver ignores duplicates.</summary>
    public bool DuplicateDeliveries { get; set; }

    /// <summary>Seconds to wait before each retry of a failed webhook, comma-separated.</summary>
    [Required, RegularExpression(@"^\s*\d+(\.\d+)?(\s*,\s*\d+(\.\d+)?)*\s*$")]
    public string RetryDelaysSeconds { get; set; } = "1,5,30,120,600";

    public IReadOnlyList<TimeSpan> RetryDelays() =>
        [.. RetryDelaysSeconds.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(s => TimeSpan.FromSeconds(double.Parse(s, CultureInfo.InvariantCulture)))];
}
