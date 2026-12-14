namespace OrderFlow.Api.Data;

/// <summary>
/// A webhook event that has been applied. Inserted in the same transaction as the order change it
/// caused, so its primary key makes a second delivery of the same event a no-op (ADR-004).
/// </summary>
public sealed class ProcessedWebhook
{
    public const int EventIdMaxLength = 64;
    public const int TypeMaxLength = 40;

    public ProcessedWebhook(string eventId, string type, DateTime receivedUtc)
    {
        EventId = eventId;
        Type = type;
        ReceivedUtc = receivedUtc;
    }

    public string EventId { get; private set; }

    public string Type { get; private set; }

    public DateTime ReceivedUtc { get; private set; }

    /// <summary>What the shop did with it, e.g. <c>paid</c> or <c>ignored: unknown order</c>.</summary>
    public string Outcome { get; set; } = string.Empty;
}
