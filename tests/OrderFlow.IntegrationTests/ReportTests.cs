using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Auth;
using OrderFlow.Api.Features.Products;
using OrderFlow.Api.Features.Reports;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

/// <summary>
/// The admin reports against real MySQL. Most tests write orders through the domain model with chosen
/// timestamps (the same rules the API uses), so every expected figure below is worked out by hand.
/// Times are UTC; Manila is UTC+8, so 16:00 UTC is midnight in Manila.
/// </summary>
public sealed class ReportTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTime Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    private async Task<Guid> NewCustomerIdAsync()
    {
        var customer = await _factory.NewCustomerAsync();
        return (await customer.GetFromJsonAsync<UserResponse>("/api/auth/me", TestApi.Json, Ct))!.Id;
    }

    /// <summary>
    /// Saves an order created at <paramref name="createdUtc"/> and moved through the given status changes,
    /// each at its own time, exactly as the API would record them.
    /// </summary>
    private async Task<Order> SeedOrderAsync(
        Guid customerId, DateTime createdUtc, IEnumerable<(ProductResponse Product, int Quantity)> lines,
        params (OrderStatus To, DateTime AtUtc)[] changes)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderFlowDbContext>();
        var address = new ShippingAddress("Ana Cruz", "12 Mabini St", "Quezon City", "1100", "+639171234567");
        var order = new Order(customerId, address,
            lines.Select(l => new OrderLineInput(l.Product.Id, l.Product.Sku, l.Product.Name, l.Product.Price, l.Quantity)).ToList(),
            createdUtc, TimeSpan.FromMinutes(15));
        foreach (var (to, at) in changes)
        {
            if (to == OrderStatus.Paid)
            {
                order.MarkPaid($"pay_{Guid.NewGuid():N}", at);
            }
            else
            {
                order.TransitionTo(to, Actor.Admin(Guid.Empty), at);
            }
        }

        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        return order;
    }

    private static async Task<T> GetAsync<T>(HttpClient client, string url)
    {
        var response = await client.GetAsync(url, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{url} → {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<T>(TestApi.Json, Ct))!;
    }

    /// <summary>
    /// The shop used by the sales tests. Current range: Manila 2–3 Nov 2026. Previous range: 31 Oct–1 Nov.
    /// </summary>
    private async Task<(HttpClient Admin, ProductResponse Mug, ProductResponse Tee)> SeedShopAsync()
    {
        var admin = await _factory.NewAdminAsync();
        var mug = await admin.CreateProductAsync(name: "Coffee mug", price: 350.00m, stock: 100);
        var tee = await admin.CreateProductAsync(name: "T-shirt", category: "Clothing", price: 499.00m, stock: 100);
        var ana = await NewCustomerIdAsync();

        // A: paid 09:05 Manila on 2 Nov.                                   → 2 Nov, 700.00
        await SeedOrderAsync(ana, Utc(11, 2, 1), [(mug, 2)], (OrderStatus.Paid, Utc(11, 2, 1, 5)));
        // B: paid 23:30 Manila on 2 Nov (still 2 Nov in UTC too).          → 2 Nov, 499.00
        await SeedOrderAsync(ana, Utc(11, 2, 15, 20), [(tee, 1)], (OrderStatus.Paid, Utc(11, 2, 15, 30)));
        // C: paid 00:30 Manila on 3 Nov, which is still 2 Nov in UTC.      → 3 Nov, 849.00
        await SeedOrderAsync(ana, Utc(11, 2, 16, 20), [(mug, 1), (tee, 1)], (OrderStatus.Paid, Utc(11, 2, 16, 30)));
        // D: paid 31 Oct (previous range), refunded 13:00 Manila on 3 Nov. → previous sale 998.00, refund on 3 Nov
        await SeedOrderAsync(ana, Utc(10, 31, 3), [(tee, 2)], (OrderStatus.Paid, Utc(10, 31, 4)), (OrderStatus.Refunded, Utc(11, 3, 5)));
        // E: paid 18:00 Manila on 1 Nov.                                   → previous, 350.00
        await SeedOrderAsync(ana, Utc(11, 1, 10), [(mug, 1)], (OrderStatus.Paid, Utc(11, 1, 10)));
        // F: never paid. G: cancelled. Neither is a sale.
        await SeedOrderAsync(ana, Utc(11, 2, 2), [(mug, 3)]);
        await SeedOrderAsync(ana, Utc(11, 3, 2), [(tee, 1)], (OrderStatus.Cancelled, Utc(11, 3, 2, 10)));
        // H: created 23:55 Manila on 3 Nov, paid at exactly midnight Manila → 4 Nov: outside the range.
        await SeedOrderAsync(ana, Utc(11, 3, 15, 55), [(mug, 1)], (OrderStatus.Paid, Utc(11, 3, 16)));
        return (admin, mug, tee);
    }

    // ---------- summary ----------

    [Fact]
    public async Task The_summary_counts_sales_on_the_day_they_were_paid_and_refunds_on_the_day_they_were_refunded()
    {
        var (admin, _, _) = await SeedShopAsync();

        var summary = await GetAsync<SummaryResponse>(admin, "/api/admin/reports/summary?from=2026-11-02&to=2026-11-03");

        // Current: A + B + C paid = 2,048.00 from 3 orders; D's 998.00 refunded on 3 Nov.
        Assert.Equal(new SalesTotals(2048.00m, 998.00m, 1050.00m, 3, 1, 682.67m), summary.Current);
        // Previous (31 Oct–1 Nov): D + E paid = 1,348.00 from 2 orders; D's refund is not in this period.
        Assert.Equal(new SalesTotals(1348.00m, 0m, 1348.00m, 2, 0, 674.00m), summary.Previous);
        Assert.Equal(new RangeDto(new(2026, 11, 2), new(2026, 11, 3), 2, "Asia/Manila", "PHP"), summary.Range);
        Assert.Equal((new DateOnly(2026, 10, 31), new DateOnly(2026, 11, 1)), (summary.PreviousRange.From, summary.PreviousRange.To));
    }

    [Fact]
    public async Task A_range_without_sales_has_zero_totals_and_no_average()
    {
        var admin = await _factory.NewAdminAsync();

        var summary = await GetAsync<SummaryResponse>(admin, "/api/admin/reports/summary?from=2026-01-01&to=2026-01-31");

        Assert.Equal(new SalesTotals(0m, 0m, 0m, 0, 0, null), summary.Current);
    }

    // ---------- sales by day ----------

    [Fact]
    public async Task Sales_by_day_uses_Manila_days_and_lists_days_without_sales()
    {
        var (admin, _, _) = await SeedShopAsync();

        var report = await GetAsync<SalesByDayResponse>(admin, "/api/admin/reports/sales-by-day?from=2026-11-01&to=2026-11-04");

        Assert.Equal(
            [
                new SalesDay(new(2026, 11, 1), 1, 350.00m, 0m, 350.00m),       // E
                new SalesDay(new(2026, 11, 2), 2, 1199.00m, 0m, 1199.00m),    // A + B (B at 23:30 Manila)
                new SalesDay(new(2026, 11, 3), 1, 849.00m, 998.00m, -149.00m), // C (00:30 Manila) and D's refund
                new SalesDay(new(2026, 11, 4), 1, 350.00m, 0m, 350.00m),       // H, paid at midnight Manila
            ],
            report.Days);
    }

    [Fact]
    public async Task Sales_by_day_has_one_row_per_day_even_when_nothing_sold()
    {
        var admin = await _factory.NewAdminAsync();

        var report = await GetAsync<SalesByDayResponse>(admin, "/api/admin/reports/sales-by-day?from=2024-01-01&to=2024-12-31");

        Assert.Equal(366, report.Days.Count); // 2024 is a leap year: the longest allowed range
        Assert.All(report.Days, d => Assert.Equal(0m, d.NetSales));
        Assert.Equal((new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)), (report.Days[0].Date, report.Days[^1].Date));
    }

    // ---------- top products ----------

    [Fact]
    public async Task Top_products_subtract_refunded_lines_and_show_each_product_under_its_current_name()
    {
        var (admin, mug, tee) = await SeedShopAsync();
        (await admin.PutAsJsonAsync($"/api/products/{tee.Id}",
            new UpdateProductRequest("Classic T-shirt", null, "Clothing", 499.00m, IsActive: true), Ct)).EnsureSuccessStatusCode();

        var report = await GetAsync<TopProductsResponse>(admin, "/api/admin/reports/top-products?from=2026-11-02&to=2026-11-03");

        // Mug: A (2) + C (1) = 3 units, 1,050.00. T-shirt: B (1) + C (1) − D refunded (2) = 0 units, 0.00.
        Assert.Equal(
            [
                new TopProduct(mug.Id, mug.Sku, "Coffee mug", 3, 1050.00m, 1.0000m),
                new TopProduct(tee.Id, tee.Sku, "Classic T-shirt", 0, 0.00m, 0.0000m),
            ],
            report.Items);
    }

    [Fact]
    public async Task Top_products_rank_by_net_sales_or_by_units_and_respect_the_limit()
    {
        var admin = await _factory.NewAdminAsync();
        var pen = await admin.CreateProductAsync(name: "Pen", price: 50.00m, stock: 100);
        var chair = await admin.CreateProductAsync(name: "Chair", price: 1000.00m, stock: 100);
        var lamp = await admin.CreateProductAsync(name: "Lamp", price: 200.00m, stock: 100);
        var ana = await NewCustomerIdAsync();
        await SeedOrderAsync(ana, Utc(11, 2, 1), [(pen, 10), (chair, 1)], (OrderStatus.Paid, Utc(11, 2, 2))); // 500 + 1,000
        await SeedOrderAsync(ana, Utc(11, 2, 3), [(lamp, 1)], (OrderStatus.Paid, Utc(11, 2, 4)));             // 200

        var byNet = await GetAsync<TopProductsResponse>(admin, "/api/admin/reports/top-products?from=2026-11-02&to=2026-11-02&limit=2");
        var byUnits = await GetAsync<TopProductsResponse>(admin, "/api/admin/reports/top-products?from=2026-11-02&to=2026-11-02&by=Units");

        // Shares are of all net sales (1,700.00), not only of the rows returned.
        Assert.Equal([(chair.Id, 0.5882m), (pen.Id, 0.2941m)], byNet.Items.Select(i => (i.ProductId, i.Share!.Value)));
        Assert.Equal([pen.Id, chair.Id, lamp.Id], byUnits.Items.Select(i => i.ProductId));
        Assert.Equal(TopProductsOrder.Units, byUnits.By);
    }

    // ---------- orders by status ----------

    [Fact]
    public async Task Orders_by_status_counts_orders_created_in_the_range_by_their_current_status()
    {
        var (admin, _, _) = await SeedShopAsync();

        var report = await GetAsync<OrdersByStatusResponse>(admin, "/api/admin/reports/orders-by-status?from=2026-11-02&to=2026-11-03");

        // Created on Manila 2–3 Nov: A, B, C, F, G and H (created 23:55 Manila on 3 Nov, paid after the range).
        // D and E were created earlier, so D's refund does not show here.
        var counts = report.Counts.ToDictionary(c => c.Status, c => c.Orders);
        Assert.Equal(Enum.GetValues<OrderStatus>().Length, report.Counts.Count); // every status listed
        Assert.Equal((4, 1, 1, 0), (counts[OrderStatus.Paid], counts[OrderStatus.PendingPayment], counts[OrderStatus.Cancelled], counts[OrderStatus.Refunded]));
        Assert.Equal(6, report.TotalOrders);
    }

    // ---------- low stock ----------

    [Fact]
    public async Task Low_stock_lists_active_products_at_or_below_the_threshold_with_their_last_30_days_of_sales()
    {
        var admin = await _factory.NewAdminAsync();
        var widget = await admin.CreateProductAsync(name: "Widget", stock: 5);
        var gadget = await admin.CreateProductAsync(name: "Gadget", stock: 2);
        await admin.CreateProductAsync(name: "Plenty", stock: 6);
        var retired = await admin.CreateProductAsync(name: "Retired", stock: 0);
        (await admin.PutAsJsonAsync($"/api/products/{retired.Id}",
            new UpdateProductRequest("Retired", null, "Kitchen", retired.Price, IsActive: false), Ct)).EnsureSuccessStatusCode();

        var ana = await NewCustomerIdAsync();
        var now = _factory.Time.GetUtcNow().UtcDateTime;
        await SeedOrderAsync(ana, now.AddDays(-2), [(widget, 3)], (OrderStatus.Paid, now.AddDays(-2)));   // counts: 3
        await SeedOrderAsync(ana, now.AddDays(-40), [(widget, 4)], (OrderStatus.Paid, now.AddDays(-40))); // too old
        await SeedOrderAsync(ana, now.AddDays(-5), [(widget, 1)],                                          // sold and refunded: 0
            (OrderStatus.Paid, now.AddDays(-5)), (OrderStatus.Refunded, now.AddDays(-1)));

        var report = await GetAsync<LowStockResponse>(admin, "/api/admin/reports/low-stock?threshold=5");

        Assert.Equal(
            [(gadget.Id, 2, 0), (widget.Id, 5, 3)],
            report.Items.Select(i => (i.ProductId, i.StockOnHand, i.UnitsSoldLast30Days)));
    }

    // ---------- a real order, end to end ----------

    [Fact]
    public async Task An_order_paid_and_refunded_through_the_real_checkout_shows_up_in_todays_figures()
    {
        var admin = await _factory.NewAdminAsync();
        var product = await admin.CreateProductAsync(price: 125.50m, stock: 10);
        var (_, order, payment) = await _factory.OrderAndStartPaymentAsync(product.Id, quantity: 2);
        await _factory.SimulatePaymentAsync(payment.PaymentId);
        await TestApi.WaitUntilAsync(async () => (await _factory.OrderAsync(order.Id)).Status == OrderStatus.Paid, "the order is paid");

        var paid = await GetAsync<SummaryResponse>(admin, "/api/admin/reports/summary"); // default: last 30 days, ending today
        (await admin.PostAsync($"/api/orders/{order.Id}/refund", null, Ct)).EnsureSuccessStatusCode();
        var refunded = await GetAsync<SummaryResponse>(admin, "/api/admin/reports/summary");
        var days = await GetAsync<SalesByDayResponse>(admin, "/api/admin/reports/sales-by-day");

        Assert.Equal(new SalesTotals(251.00m, 0m, 251.00m, 1, 0, 251.00m), paid.Current);
        Assert.Equal(new SalesTotals(251.00m, 251.00m, 0m, 1, 1, 251.00m), refunded.Current);
        Assert.Equal(30, days.Days.Count);
        Assert.Equal(new SalesDay(days.Range.To, 1, 251.00m, 251.00m, 0m), days.Days[^1]); // today, in Manila
    }

    // ---------- validation and access ----------

    [Theory]
    [InlineData("/api/admin/reports/summary?from=2026-11-05&to=2026-11-01")]   // backwards
    [InlineData("/api/admin/reports/sales-by-day?from=2025-01-01&to=2026-01-02")] // longer than 366 days
    [InlineData("/api/admin/reports/summary?from=2026-02-30")]                // not a date
    [InlineData("/api/admin/reports/top-products?limit=0")]
    [InlineData("/api/admin/reports/top-products?limit=51")]
    [InlineData("/api/admin/reports/top-products?by=price")]
    [InlineData("/api/admin/reports/low-stock?threshold=-1")]
    public async Task Bad_parameters_are_a_400(string url)
    {
        var admin = await _factory.NewAdminAsync();

        var response = await admin.GetAsync(url, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_backwards_range_explains_itself_as_a_validation_problem()
    {
        var admin = await _factory.NewAdminAsync();

        var response = await admin.GetAsync("/api/admin/reports/summary?from=2026-11-05&to=2026-11-01", Ct);

        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("'from' must be on or before 'to'.", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("sales-by-day")]
    [InlineData("top-products")]
    [InlineData("orders-by-status")]
    [InlineData("low-stock")]
    public async Task Reports_are_for_admins_only(string report)
    {
        var anonymous = _factory.CreateClient();
        var customer = await _factory.NewCustomerAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/admin/reports/{report}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync($"/api/admin/reports/{report}", Ct)).StatusCode);
    }

    // ---------- time-zone support in MySQL ----------

    [Fact]
    public async Task MySQL_can_convert_to_the_shop_time_zone_but_not_to_an_unknown_one()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var queries = scope.ServiceProvider.GetRequiredService<ReportQueries>();

        Assert.True(await queries.CanConvertToAsync("Asia/Manila", Ct));
        Assert.False(await queries.CanConvertToAsync("Mars/Olympus_Mons", Ct)); // what a server without time-zone tables returns for every zone
    }

    public void Dispose() => _factory.Dispose();
}
