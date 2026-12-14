using System.ComponentModel.DataAnnotations;

namespace OrderFlow.Api.Infrastructure.Payments;

/// <summary>Payment gateway settings, bound from the "Payments" configuration section.</summary>
public sealed class PaymentsOptions
{
    public const string SectionName = "Payments";

    /// <summary>The gateway's merchant API, e.g. <c>http://fakepay:8080</c>.</summary>
    [Required, Url]
    public string BaseUrl { get; set; } = string.Empty;

    [Required, MinLength(16)]
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Shared secret the gateway signs webhooks with.</summary>
    [Required, MinLength(16)]
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Webhooks signed longer ago than this are rejected, to limit replays.</summary>
    [Range(30, 3600)]
    public int WebhookToleranceSeconds { get; set; } = 300;
}
