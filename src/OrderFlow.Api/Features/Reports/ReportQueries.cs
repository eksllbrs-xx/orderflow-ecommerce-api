using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OrderFlow.Api.Data;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Reports;

/// <summary>
/// The report queries (ADR-010). Each report is one aggregate SQL statement: MySQL does the counting
/// and the API receives at most a few hundred rows. Sales come from <c>order_history</c>: a sale is the
/// row where an order became Paid, a refund the row where it became Refunded. Days are grouped in the
/// shop's time zone with <c>CONVERT_TZ</c>, while the <c>WHERE</c> clauses compare plain UTC
/// timestamps so that the <c>(To, AtUtc)</c> index can be used.
/// </summary>
public sealed class ReportQueries(OrderFlowDbContext db)
{
    public const int MaxLowStockItems = 100;

    private const string Paid = nameof(OrderStatus.Paid);
    private const string Refunded = nameof(OrderStatus.Refunded);

    public async Task<(SalesTotals Current, SalesTotals Previous)> SummaryAsync(ReportRange range, ReportRange previous, CancellationToken ct)
    {
        const string sql = """
            SELECT
              COALESCE(SUM(h.AtUtc >= @start AND h.`To` = @paid), 0)                            AS cur_paid,
              COALESCE(SUM(CASE WHEN h.AtUtc >= @start AND h.`To` = @paid THEN o.Total END), 0)     AS cur_gross,
              COALESCE(SUM(h.AtUtc >= @start AND h.`To` = @refunded), 0)                        AS cur_refunded,
              COALESCE(SUM(CASE WHEN h.AtUtc >= @start AND h.`To` = @refunded THEN o.Total END), 0) AS cur_refunds,
              COALESCE(SUM(h.AtUtc < @start AND h.`To` = @paid), 0)                             AS prev_paid,
              COALESCE(SUM(CASE WHEN h.AtUtc < @start AND h.`To` = @paid THEN o.Total END), 0)      AS prev_gross,
              COALESCE(SUM(h.AtUtc < @start AND h.`To` = @refunded), 0)                         AS prev_refunded,
              COALESCE(SUM(CASE WHEN h.AtUtc < @start AND h.`To` = @refunded THEN o.Total END), 0)  AS prev_refunds
            FROM order_history h
            JOIN orders o ON o.Id = h.OrderId
            WHERE h.`To` IN (@paid, @refunded) AND h.AtUtc >= @prevStart AND h.AtUtc < @end
            """;

        var totals = await QueryAsync(sql, r => (
                Current: Totals(Int(r, "cur_paid"), Dec(r, "cur_gross"), Int(r, "cur_refunded"), Dec(r, "cur_refunds")),
                Previous: Totals(Int(r, "prev_paid"), Dec(r, "prev_gross"), Int(r, "prev_refunded"), Dec(r, "prev_refunds"))),
            ct, ("start", range.StartUtc), ("end", range.EndUtc), ("prevStart", previous.StartUtc));
        return totals.Single();
    }

    public async Task<IReadOnlyList<SalesDay>> SalesByDayAsync(ReportRange range, string timeZone, CancellationToken ct)
    {
        const string sql = """
            SELECT
              DATE(CONVERT_TZ(h.AtUtc, '+00:00', @zone))                         AS day,
              SUM(h.`To` = @paid)                                                AS paid_orders,
              COALESCE(SUM(CASE WHEN h.`To` = @paid THEN o.Total END), 0)        AS gross,
              COALESCE(SUM(CASE WHEN h.`To` = @refunded THEN o.Total END), 0)    AS refunds
            FROM order_history h
            JOIN orders o ON o.Id = h.OrderId
            WHERE h.`To` IN (@paid, @refunded) AND h.AtUtc >= @start AND h.AtUtc < @end
            GROUP BY day
            """;

        var rows = await QueryAsync(sql, r => new SalesDay(
                DateOnly.FromDateTime(r.GetDateTime(r.GetOrdinal("day"))),
                Int(r, "paid_orders"),
                Dec(r, "gross"),
                Dec(r, "refunds"),
                Dec(r, "gross") - Dec(r, "refunds")),
            ct, ("zone", timeZone), ("start", range.StartUtc), ("end", range.EndUtc));

        // One row per day, including days with no sales, so a chart shows gaps as zeros.
        var byDay = rows.ToDictionary(d => d.Date);
        return Enumerable.Range(0, range.Days)
            .Select(i => range.From.AddDays(i))
            .Select(day => byDay.GetValueOrDefault(day) ?? new SalesDay(day, 0, 0m, 0m, 0m))
            .ToList();
    }

    public async Task<IReadOnlyList<TopProduct>> TopProductsAsync(ReportRange range, TopProductsOrder by, int limit, CancellationToken ct)
    {
        // Lines of orders paid in the range count positive; lines of orders refunded in the range count negative.
        // The share is taken against the net sales of all products (a window over the grouped rows), before LIMIT.
        // JOIN_ORDER: without it MySQL 8.4 started from every order line ever sold and looked up each one's
        // history, so the query grew with the shop's whole history instead of with the range (measured with
        // EXPLAIN ANALYZE on the demo data: 7 days went from 2,015 lines read in 10.9 ms to 136 in 0.6 ms).
        var orderBy = by == TopProductsOrder.Units ? "units DESC, net DESC" : "net DESC, units DESC";
        var sql = $"""
            SELECT /*+ JOIN_ORDER(h, l, p) */
              l.ProductId                                                                   AS product_id,
              COALESCE(MAX(p.Sku), MAX(l.Sku))                                              AS sku,
              COALESCE(MAX(p.Name), MAX(l.Name))                                            AS name,
              SUM(CASE WHEN h.`To` = @paid THEN l.Quantity ELSE -l.Quantity END)            AS units,
              SUM(CASE WHEN h.`To` = @paid THEN 1 ELSE -1 END * l.UnitPrice * l.Quantity)    AS net,
              SUM(SUM(CASE WHEN h.`To` = @paid THEN 1 ELSE -1 END * l.UnitPrice * l.Quantity)) OVER () AS total_net
            FROM order_history h
            JOIN order_lines l ON l.OrderId = h.OrderId
            LEFT JOIN products p ON p.Id = l.ProductId
            WHERE h.`To` IN (@paid, @refunded) AND h.AtUtc >= @start AND h.AtUtc < @end
            GROUP BY l.ProductId
            ORDER BY {orderBy}, sku
            LIMIT @limit
            """;

        return await QueryAsync(sql, r =>
            {
                var net = Dec(r, "net");
                var totalNet = Dec(r, "total_net");
                return new TopProduct(
                    Guid(r, "product_id"),
                    r.GetString(r.GetOrdinal("sku")),
                    r.GetString(r.GetOrdinal("name")),
                    Int(r, "units"),
                    net,
                    totalNet > 0 ? Math.Round(net / totalNet, 4) : null);
            },
            ct, ("start", range.StartUtc), ("end", range.EndUtc), ("limit", limit));
    }

    public async Task<IReadOnlyList<StatusCount>> OrdersByStatusAsync(ReportRange range, CancellationToken ct)
    {
        const string sql = """
            SELECT Status AS status, COUNT(*) AS orders
            FROM orders
            WHERE CreatedUtc >= @start AND CreatedUtc < @end
            GROUP BY Status
            """;

        var rows = await QueryAsync(sql, r => (
                Status: Enum.Parse<OrderStatus>(r.GetString(r.GetOrdinal("status"))),
                Orders: Int(r, "orders")),
            ct, ("start", range.StartUtc), ("end", range.EndUtc));

        var counts = rows.ToDictionary(r => r.Status, r => r.Orders);
        return Enum.GetValues<OrderStatus>().Select(s => new StatusCount(s, counts.GetValueOrDefault(s))).ToList();
    }

    public async Task<IReadOnlyList<LowStockItem>> LowStockAsync(int threshold, DateTime salesSinceUtc, CancellationToken ct)
    {
        const string sql = """
            SELECT p.Id AS product_id, p.Sku AS sku, p.Name AS name, p.Category AS category, p.StockOnHand AS stock,
              COALESCE((
                SELECT SUM(CASE WHEN h.`To` = @paid THEN l.Quantity ELSE -l.Quantity END)
                FROM order_lines l
                JOIN order_history h ON h.OrderId = l.OrderId
                WHERE l.ProductId = p.Id AND h.`To` IN (@paid, @refunded) AND h.AtUtc >= @since
              ), 0) AS sold
            FROM products p
            WHERE p.IsActive AND p.StockOnHand <= @threshold
            ORDER BY p.StockOnHand, p.Sku
            LIMIT @limit
            """;

        return await QueryAsync(sql, r => new LowStockItem(
                Guid(r, "product_id"),
                r.GetString(r.GetOrdinal("sku")),
                r.GetString(r.GetOrdinal("name")),
                r.GetString(r.GetOrdinal("category")),
                Int(r, "stock"),
                Int(r, "sold")),
            ct, ("threshold", threshold), ("since", salesSinceUtc), ("limit", MaxLowStockItems));
    }

    /// <summary>True if MySQL can convert to the zone, i.e. its time-zone tables are loaded (ADR-010).</summary>
    public async Task<bool> CanConvertToAsync(string timeZone, CancellationToken ct)
    {
        var rows = await QueryAsync("SELECT CONVERT_TZ('2000-01-01 00:00:00', '+00:00', @zone) IS NOT NULL AS ok",
            r => Int(r, "ok") == 1, ct, ("zone", timeZone));
        return rows.Single();
    }

    private static SalesTotals Totals(int paidOrders, decimal gross, int refundedOrders, decimal refunds) =>
        new(gross, refunds, gross - refunds, paidOrders, refundedOrders,
            paidOrders == 0 ? null : Math.Round(gross / paidOrders, 2, MidpointRounding.AwayFromZero));

    /// <summary>Runs a query with named parameters on the context's connection and maps each row.</summary>
    private async Task<List<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync(ct);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            foreach (var (name, value) in parameters.Append(("paid", Paid)).Append(("refunded", Refunded)))
            {
                if (!sql.Contains('@' + name, StringComparison.Ordinal))
                {
                    continue;
                }

                var parameter = command.CreateParameter();
                parameter.ParameterName = '@' + name;
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }

            var rows = new List<T>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(map(reader));
            }

            return rows;
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync();
            }
        }
    }

    // MySQL returns SUM(...) as DECIMAL and COUNT(*) as BIGINT; convert explicitly rather than rely on driver types.
    private static int Int(DbDataReader r, string column) => Convert.ToInt32(r.GetValue(r.GetOrdinal(column)), CultureInfo.InvariantCulture);

    private static decimal Dec(DbDataReader r, string column) => Convert.ToDecimal(r.GetValue(r.GetOrdinal(column)), CultureInfo.InvariantCulture);

    private static Guid Guid(DbDataReader r, string column) => r.GetValue(r.GetOrdinal(column)) switch
    {
        Guid g => g,
        var other => System.Guid.Parse(Convert.ToString(other, CultureInfo.InvariantCulture)!),
    };
}
