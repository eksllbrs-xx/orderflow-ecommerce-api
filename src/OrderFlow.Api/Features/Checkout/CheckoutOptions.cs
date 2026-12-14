using System.ComponentModel.DataAnnotations;

namespace OrderFlow.Api.Features.Checkout;

/// <summary>Checkout settings, bound from the "Checkout" configuration section.</summary>
public sealed class CheckoutOptions
{
    public const string SectionName = "Checkout";

    /// <summary>An unpaid order expires (and returns its stock) after this many minutes.</summary>
    [Range(1, 24 * 60)]
    public int PaymentWindowMinutes { get; set; } = 15;

    /// <summary>How long an Idempotency-Key is remembered.</summary>
    [Range(1, 7 * 24)]
    public int IdempotencyKeyHours { get; set; } = 24;

    /// <summary>A key still "in progress" after this long belongs to a request that died, and may be reused.</summary>
    [Range(1, 60)]
    public int AbandonedKeyMinutes { get; set; } = 5;

    /// <summary>How often the background worker looks for expired orders.</summary>
    [Range(1, 3600)]
    public int ExpiryScanSeconds { get; set; } = 30;

    /// <summary>Turns the expiry worker off (the integration tests run expiry explicitly instead).</summary>
    public bool ExpiryWorkerEnabled { get; set; } = true;
}
