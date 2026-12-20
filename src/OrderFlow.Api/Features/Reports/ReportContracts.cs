using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Reports;

/// <summary>The days a report covers, both inclusive, as calendar days in <see cref="TimeZone"/>.</summary>
public sealed record RangeDto(DateOnly From, DateOnly To, int Days, string TimeZone, string Currency)
{
    public static RangeDto Of(ReportRange range, string timeZone) =>
        new(range.From, range.To, range.Days, timeZone, Order.Currency);
}

/// <summary>Sales figures for a period. A sale counts when the order is paid, a refund when it is refunded (ADR-010).</summary>
public sealed record SalesTotals(
    decimal GrossSales,
    decimal Refunds,
    decimal NetSales,
    int PaidOrders,
    int RefundedOrders,
    decimal? AverageOrderValue);

public sealed record SummaryResponse(RangeDto Range, RangeDto PreviousRange, SalesTotals Current, SalesTotals Previous);

public sealed record SalesDay(DateOnly Date, int PaidOrders, decimal GrossSales, decimal Refunds, decimal NetSales);

public sealed record SalesByDayResponse(RangeDto Range, IReadOnlyList<SalesDay> Days);

public enum TopProductsOrder
{
    NetSales,
    Units,
}

/// <summary>A product's sales in the range: paid lines minus lines of orders refunded in the range.</summary>
/// <param name="Share">Share of the range's net sales, between 0 and 1 (null when net sales are zero or less).</param>
public sealed record TopProduct(Guid ProductId, string Sku, string Name, int Units, decimal NetSales, decimal? Share);

public sealed record TopProductsResponse(RangeDto Range, TopProductsOrder By, IReadOnlyList<TopProduct> Items);

public sealed record StatusCount(OrderStatus Status, int Orders);

/// <summary>Orders created in the range, by their current status. Every status is listed, zeros included.</summary>
public sealed record OrdersByStatusResponse(RangeDto Range, int TotalOrders, IReadOnlyList<StatusCount> Counts);

public sealed record LowStockItem(Guid ProductId, string Sku, string Name, string Category, int StockOnHand, int UnitsSoldLast30Days);

public sealed record LowStockResponse(int Threshold, string TimeZone, IReadOnlyList<LowStockItem> Items);
