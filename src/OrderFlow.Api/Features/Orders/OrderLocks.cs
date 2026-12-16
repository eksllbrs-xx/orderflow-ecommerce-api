using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;

namespace OrderFlow.Api.Features.Orders;

/// <summary>
/// Locks an order's row for the rest of the current transaction (ADR-009).
/// </summary>
/// <remarks>
/// Every status change inserts an <c>order_status_changes</c> row and updates the order. In InnoDB,
/// the insert takes a shared lock on the parent order row (foreign-key check), and the update then
/// needs an exclusive one. Two requests changing the same order at once would each hold the shared
/// lock and wait for the other: MySQL breaks that deadlock by failing one of them, which surfaced as
/// a 500. Taking the exclusive lock first makes concurrent changes queue instead. The Version
/// concurrency token stays as a second line of defence.
/// </remarks>
public static class OrderLocks
{
    /// <summary>Call inside a transaction, before reading the order. Returns false if there is no such order.</summary>
    public static async Task<bool> LockAsync(OrderFlowDbContext db, Guid orderId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Locking an order needs a transaction; the lock would end with the statement.");
        }

        var locked = await db.Database
            .SqlQuery<Guid>($"SELECT Id AS Value FROM orders WHERE Id = {orderId} FOR UPDATE")
            .ToListAsync(ct);
        return locked.Count == 1;
    }
}
