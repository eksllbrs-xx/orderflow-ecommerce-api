using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Api.Infrastructure;
using OrderFlow.Api.Infrastructure.Payments;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Payments;

public sealed record PaymentEventData(string PaymentId, string Reference, decimal Amount, string Currency);

/// <summary>A webhook event from the gateway, as FakePay sends it.</summary>
public sealed record PaymentEvent(string Id, string Type, DateTimeOffset CreatedAt, PaymentEventData Data)
{
    public const string PaymentSucceeded = "payment.succeeded";
    public const string PaymentFailed = "payment.failed";
}

/// <summary>
/// Applies a verified webhook event to its order, at most once (ADR-004). The event id is recorded in
/// <c>processed_webhooks</c> in the same transaction as the order change, so a duplicate delivery hits
/// the primary key and changes nothing. If the expiry worker or a cancel changes the order at the same
/// moment, the order's Version check fails and the event is applied again to the fresh state.
/// </summary>
public sealed partial class PaymentWebhookProcessor(
    OrderFlowDbContext db, IPaymentGateway gateway, TimeProvider time, ILogger<PaymentWebhookProcessor> logger)
{
    public const string Duplicate = "duplicate";
    private const int MaxAttempts = 3;

    /// <summary>Returns what was done, e.g. <c>paid</c> or <c>duplicate</c>. Throws if the event should be retried by the gateway.</summary>
    public async Task<string> ProcessAsync(PaymentEvent evt, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var now = time.GetUtcNow().UtcDateTime;
            var record = new ProcessedWebhook(evt.Id, evt.Type, now);
            db.ProcessedWebhooks.Add(record);
            try
            {
                // Claims the event first. A concurrent delivery of the same event waits on this row
                // and then fails on the primary key once this transaction commits.
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                await tx.RollbackAsync(ct);
                LogDuplicate(evt.Id);
                return Duplicate;
            }

            try
            {
                record.Outcome = await ApplyAsync(evt, now, ct);
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                await tx.RollbackAsync(ct);
                LogConcurrentChange(evt.Id, attempt);
                continue;
            }

            await tx.CommitAsync(ct);
            LogApplied(evt.Id, evt.Type, record.Outcome);
            return record.Outcome;
        }
    }

    private async Task<string> ApplyAsync(PaymentEvent evt, DateTime now, CancellationToken ct)
    {
        var order = Guid.TryParse(evt.Data.Reference, out var orderId) && await OrderLocks.LockAsync(db, orderId, ct) // ADR-009
            ? await db.Orders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == orderId, ct)
            : null;
        if (order is null)
        {
            LogUnknownOrder(evt.Id, evt.Data.Reference);
            return "ignored: unknown order";
        }

        switch (evt.Type)
        {
            case PaymentEvent.PaymentSucceeded when evt.Data.Amount != order.Total || evt.Data.Currency != Order.Currency:
                LogAmountMismatch(evt.Id, order.Id, evt.Data.Amount, evt.Data.Currency, order.Total);
                return "ignored: amount mismatch";

            case PaymentEvent.PaymentSucceeded when order.Status == OrderStatus.PendingPayment:
                // Still waiting, even if the payment window has just passed but the expiry worker
                // hasn't run yet: the stock is still reserved, so the payment is accepted.
                order.MarkPaid(evt.Data.PaymentId, now);
                return "paid";

            case PaymentEvent.PaymentSucceeded when order.NeedsLatePaymentRefund:
                // The order expired, was cancelled or failed before this arrived: its stock is gone, so
                // the money goes back (FR-12). If the refund call fails, the exception rolls everything
                // back, the webhook gets a 5xx and the gateway retries it later. Refunds are idempotent.
                await gateway.RefundAsync(evt.Data.PaymentId, ct);
                order.RecordLatePaymentRefund(now);
                return $"refunded: order was {order.Status}";

            case PaymentEvent.PaymentFailed when order.Status == OrderStatus.PendingPayment:
                order.TransitionTo(OrderStatus.PaymentFailed, Actor.PaymentGateway, now);
                await db.SaveChangesAsync(ct); // the Version check first, so stock is released only by the winner
                await StockReservations.ReleaseAsync(db, order, ct);
                return "payment failed: stock released";

            default:
                return $"ignored: order is {order.Status}";
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookEventId} ({Type}): {Outcome}")]
    private partial void LogApplied(string webhookEventId, string type, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookEventId} was already processed; ignoring the repeat")]
    private partial void LogDuplicate(string webhookEventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookEventId}: order changed concurrently (attempt {Attempt}); retrying")]
    private partial void LogConcurrentChange(string webhookEventId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookEventId} refers to unknown order {Reference}")]
    private partial void LogUnknownOrder(string webhookEventId, string reference);

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook {WebhookEventId} for order {OrderId}: paid {Amount} {Currency}, but the order total is {Total}")]
    private partial void LogAmountMismatch(string webhookEventId, Guid orderId, decimal amount, string currency, decimal total);
}
