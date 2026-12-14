namespace OrderFlow.Api.Data;

/// <summary>
/// One Idempotency-Key a customer has used (ADR-003). Inserted before the work starts, so its
/// primary key (UserId, Key) lets exactly one of several identical concurrent requests proceed.
/// The finished response is stored on it and replayed to repeats.
/// </summary>
public sealed class IdempotencyRecord
{
    public const int KeyMaxLength = 100;

    // Required by EF Core.
    private IdempotencyRecord()
    {
        Key = RequestHash = string.Empty;
    }

    public IdempotencyRecord(Guid userId, string key, string requestHash, DateTime createdUtc)
    {
        UserId = userId;
        Key = key;
        RequestHash = requestHash;
        CreatedUtc = createdUtc;
    }

    public Guid UserId { get; private set; }

    public string Key { get; private set; }

    /// <summary>SHA-256 of the request body, to detect a key reused for a different request.</summary>
    public string RequestHash { get; private set; }

    public DateTime CreatedUtc { get; private set; }

    /// <summary>Null while the first request is still being processed.</summary>
    public int? StatusCode { get; private set; }

    public string? ResponseBody { get; private set; }

    public string? Location { get; private set; }

    public bool IsComplete => StatusCode is not null;

    public void Complete(int statusCode, string responseBody, string? location)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        Location = location;
    }
}
