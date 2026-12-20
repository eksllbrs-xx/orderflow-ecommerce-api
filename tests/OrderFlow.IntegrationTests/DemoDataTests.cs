extern alias demodata;

using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Reports;
using demodata::OrderFlow.DemoData;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

/// <summary>The demo-data generator writes valid history that the reports can read.</summary>
public sealed class DemoDataTests(ContainersFixture containers) : IDisposable
{
    private static readonly TimeZoneInfo Manila = TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila");

    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_same_seed_gives_the_same_shop_and_nothing_is_dated_in_the_future()
    {
        var now = new DateTime(2026, 12, 20, 6, 0, 0, DateTimeKind.Utc);

        var first = new DemoDataGenerator(7).Generate(now, 60, Manila);
        var second = new DemoDataGenerator(7).Generate(now, 60, Manila);

        Assert.Equal(first.Orders.Select(o => (o.Total, o.Status, o.CreatedUtc)), second.Orders.Select(o => (o.Total, o.Status, o.CreatedUtc)));
        Assert.All(first.Orders.SelectMany(o => o.History), h => Assert.True(h.AtUtc <= now));
        Assert.All(first.Products, p => Assert.StartsWith(DemoDataGenerator.SkuPrefix, p.Sku, StringComparison.Ordinal));
        Assert.All(first.Customers, c => Assert.EndsWith(DemoDataGenerator.EmailDomain, c.Email, StringComparison.Ordinal));
        Assert.True(first.Orders.Count > 300, $"only {first.Orders.Count} orders in 60 days");
    }

    [Fact]
    public async Task Saved_demo_data_matches_what_the_reports_return()
    {
        var now = _factory.Time.GetUtcNow().UtcDateTime;
        var data = new DemoDataGenerator(42).Generate(now, 120, Manila);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderFlowDbContext>();
            db.Products.AddRange(data.Products);
            db.Users.AddRange(data.Customers);
            db.Orders.AddRange(data.Orders);
            await db.SaveChangesAsync(Ct);
        }

        var admin = await _factory.NewAdminAsync();
        var days = (await admin.GetFromJsonAsync<SalesByDayResponse>("/api/admin/reports/sales-by-day?from=2000-01-01&to=2000-01-01", TestApi.Json, Ct))!;
        Assert.Single(days.Days); // warm-up: the endpoint works on this database

        // Compare the whole last 90 days with the same figures worked out in C# from the generated orders.
        var summary = (await admin.GetFromJsonAsync<SummaryResponse>("/api/admin/reports/summary", TestApi.Json, Ct))!;
        var range = ReportRange.Create(summary.Range.From, summary.Range.To, Manila);
        var paid = data.Orders.Where(o => o.History.Any(h => h.To == OrderStatus.Paid && h.AtUtc >= range.StartUtc && h.AtUtc < range.EndUtc)).ToList();
        var refunded = data.Orders.Where(o => o.History.Any(h => h.To == OrderStatus.Refunded && h.AtUtc >= range.StartUtc && h.AtUtc < range.EndUtc)).ToList();

        Assert.Equal(paid.Count, summary.Current.PaidOrders);
        Assert.Equal(paid.Sum(o => o.Total), summary.Current.GrossSales);
        Assert.Equal(refunded.Sum(o => o.Total), summary.Current.Refunds);
        Assert.True(summary.Current.PaidOrders > 100 && summary.Current.RefundedOrders > 0, "the demo shop should have sales and some refunds");

        var lowStock = (await admin.GetFromJsonAsync<LowStockResponse>("/api/admin/reports/low-stock", TestApi.Json, Ct))!;
        Assert.Equal(["DEMO-PEN-01", "DEMO-LAMP-01", "DEMO-HOODIE-01", "DEMO-TUMBLER-01"], lowStock.Items.Select(i => i.Sku));

        var statuses = await _factory.QueryDbAsync(db => db.Orders.Select(o => o.Status).Distinct().ToListAsync(Ct));
        Assert.Superset(new HashSet<OrderStatus> { OrderStatus.Delivered, OrderStatus.Shipped, OrderStatus.Refunded, OrderStatus.Expired, OrderStatus.Cancelled, OrderStatus.PaymentFailed }, statuses.ToHashSet());
    }

    public void Dispose() => _factory.Dispose();
}
