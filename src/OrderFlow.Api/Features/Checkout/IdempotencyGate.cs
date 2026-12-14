using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderFlow.Api.Data;
using OrderFlow.Api.Infrastructure;

namespace OrderFlow.Api.Features.Checkout;

/// <summary>
/// Implements the Idempotency-Key rules of ADR-003. <see cref="EnterAsync"/> either claims the key
/// (the caller then does the work) or returns the response a repeat should get.
/// </summary>
public sealed class IdempotencyGate(OrderFlowDbContext db, TimeProvider time, IOptions<CheckoutOptions> options)
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public sealed record Entry(IdempotencyRecord? Claimed, IResult? Response);

    public static string Hash<T>(T request, JsonSerializerOptions json) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, json)));

    public async Task<Entry> EnterAsync(Guid userId, string key, string requestHash, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var record = new IdempotencyRecord(userId, key, requestHash, now);
            db.IdempotencyKeys.Add(record);
            try
            {
                await db.SaveChangesAsync(ct); // the primary key (UserId, Key) decides who goes first
                return new Entry(record, null);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                db.ChangeTracker.Clear();
            }

            var existing = await db.IdempotencyKeys.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == userId && r.Key == key, ct);
            if (existing is null)
            {
                continue; // removed in the meantime: try again
            }

            var settings = options.Value;
            var expired = existing.CreatedUtc < now.AddHours(-settings.IdempotencyKeyHours);
            var abandoned = !existing.IsComplete && existing.CreatedUtc < now.AddMinutes(-settings.AbandonedKeyMinutes);
            if (expired || abandoned)
            {
                await ForgetAsync(userId, key, ct);
                continue;
            }

            if (existing.RequestHash != requestHash)
            {
                return new Entry(null, TypedResults.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Idempotency-Key reused",
                    detail: "This Idempotency-Key was already used for a different request. Use a new key for a new checkout."));
            }

            if (!existing.IsComplete)
            {
                return new Entry(null, TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                    title: "Request in progress",
                    detail: "A request with this Idempotency-Key is still being processed. Retry shortly with the same key."));
            }

            return new Entry(null, new ReplayResult(existing.StatusCode!.Value, existing.ResponseBody!, existing.Location));
        }

        throw new InvalidOperationException($"Could not claim Idempotency-Key '{key}'.");
    }

    /// <summary>Releases a key whose request failed, so the client can retry with the same key.</summary>
    public Task ForgetAsync(Guid userId, string key, CancellationToken ct) =>
        db.IdempotencyKeys.Where(r => r.UserId == userId && r.Key == key).ExecuteDeleteAsync(ct);

    /// <summary>Sends a stored response again, byte for byte, marked as a replay.</summary>
    private sealed class ReplayResult(int statusCode, string body, string? location) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            httpContext.Response.Headers[ReplayedHeader] = "true";
            if (location is not null)
            {
                httpContext.Response.Headers.Location = location;
            }

            await httpContext.Response.WriteAsync(body, httpContext.RequestAborted);
        }
    }
}
