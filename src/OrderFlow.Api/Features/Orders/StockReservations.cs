using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Orders;

/// <summary>
/// Reserves and returns stock with single conditional UPDATE statements (ADR-002).
/// Lines are always processed in product-id order, so two transactions touching the same
/// products lock the rows in the same order and cannot deadlock each other.
/// </summary>
public static class StockReservations
{
    /// <summary>Takes stock for every line. Returns the SKUs that could not be reserved (caller must roll back).</summary>
    public static async Task<IReadOnlyList<string>> TryReserveAsync(
        OrderFlowDbContext db, IEnumerable<(Guid ProductId, string Sku, int Quantity)> lines, CancellationToken ct)
    {
        var shortSkus = new List<string>();
        foreach (var (productId, sku, quantity) in lines.OrderBy(l => l.ProductId))
        {
            var reserved = await db.Products
                .Where(p => p.Id == productId && p.IsActive && p.StockOnHand >= quantity)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.StockOnHand, p => p.StockOnHand - quantity), ct);
            if (reserved == 0)
            {
                shortSkus.Add(sku);
            }
        }

        return shortSkus;
    }

    /// <summary>Gives an unpaid order's stock back (cancel, expiry, failed payment).</summary>
    public static async Task ReleaseAsync(OrderFlowDbContext db, Order order, CancellationToken ct)
    {
        foreach (var line in order.Lines.OrderBy(l => l.ProductId))
        {
            await db.Products
                .Where(p => p.Id == line.ProductId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.StockOnHand, p => p.StockOnHand + line.Quantity), ct);
        }
    }
}
