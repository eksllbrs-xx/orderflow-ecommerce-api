using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Checkout;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Orders;

public sealed record ExpiryRun(int OrdersExpired, int IdempotencyKeysDeleted);

/// <summary>
/// Expires unpaid orders whose payment window has passed and returns their stock (FR-9), and deletes
/// idempotency keys older than their lifetime. Run periodically by <see cref="OrderExpiryWorker"/>.
/// </summary>
public sealed class OrderExpiry(OrderFlowDbContext db, IOptions<CheckoutOptions> options, TimeProvider time)
{
    public const int BatchSize = 100;

    public async Task<ExpiryRun> RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var due = await db.Orders.AsNoTracking()
            .Where(o => o.Status == OrderStatus.PendingPayment && o.ExpiresUtc <= now) // index (Status, ExpiresUtc)
            .OrderBy(o => o.ExpiresUtc)
            .Select(o => o.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        var expired = 0;
        foreach (var id in due)
        {
            if (await TryExpireAsync(id, now, ct))
            {
                expired++;
            }
        }

        var keyCutoff = now - TimeSpan.FromHours(options.Value.IdempotencyKeyHours);
        var keysDeleted = await db.IdempotencyKeys.Where(k => k.CreatedUtc < keyCutoff).ExecuteDeleteAsync(ct);
        return new ExpiryRun(expired, keysDeleted);
    }

    private async Task<bool> TryExpireAsync(Guid id, DateTime now, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OrderLocks.LockAsync(db, id, ct); // a payment for this order waits, or is waited for (ADR-009)
        var order = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == id, ct);
        if (order.Status != OrderStatus.PendingPayment)
        {
            return false; // paid or cancelled since the query above
        }

        order.TransitionTo(OrderStatus.Expired, Actor.Expiry, now);
        try
        {
            await db.SaveChangesAsync(ct); // Version check: if a payment landed meanwhile, it wins
        }
        catch (DbUpdateConcurrencyException)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        await StockReservations.ReleaseAsync(db, order, ct);
        await tx.CommitAsync(ct);
        return true;
    }
}

/// <summary>Runs <see cref="OrderExpiry"/> every <c>Checkout:ExpiryScanSeconds</c>.</summary>
public sealed partial class OrderExpiryWorker(
    IServiceScopeFactory scopes, IOptions<CheckoutOptions> options, TimeProvider time, ILogger<OrderExpiryWorker> logger)
    : BackgroundService
{
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "One failed run (e.g. the database restarting) must not stop the worker.")]
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ExpiryWorkerEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.ExpiryScanSeconds), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var run = await scope.ServiceProvider.GetRequiredService<OrderExpiry>().RunOnceAsync(stoppingToken);
                if (run.OrdersExpired > 0 || run.IdempotencyKeysDeleted > 0)
                {
                    LogRun(run.OrdersExpired, run.IdempotencyKeysDeleted);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogFailed(ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Expired {Orders} unpaid orders; deleted {Keys} old idempotency keys")]
    private partial void LogRun(int orders, int keys);

    [LoggerMessage(Level = LogLevel.Error, Message = "Order expiry run failed; will try again on the next tick")]
    private partial void LogFailed(Exception exception);
}
