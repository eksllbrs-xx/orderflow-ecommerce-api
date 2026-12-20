using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using OrderFlow.Api.Infrastructure.Auth;

namespace OrderFlow.Api.Features.Reports;

/// <summary>
/// Read-only sales reports for admins (used by the OrderFlow Insights dashboard). Ranges are calendar
/// days in the shop's time zone, both inclusive; without them a report covers the last 30 days.
/// </summary>
public static class ReportEndpoints
{
    public static IServiceCollection AddReports(this IServiceCollection services)
    {
        services.AddOptions<ReportOptions>()
            .BindConfiguration(ReportOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<ReportQueries>();
        return services;
    }

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/admin/reports")
            .WithTags("Reports")
            .RequireAuthorization(AuthServiceCollectionExtensions.AdminOnlyPolicy);

        group.MapGet("/summary", Summary).WithSummary("Sales, refunds and orders for a range, with the previous range of the same length");
        group.MapGet("/sales-by-day", SalesByDay).WithSummary("Sales and refunds per day, days without sales included");
        group.MapGet("/top-products", TopProducts).WithSummary("Best-selling products in a range, by net sales or units");
        group.MapGet("/orders-by-status", OrdersByStatus).WithSummary("Orders created in a range, by current status");
        group.MapGet("/low-stock", LowStock).WithSummary("Active products at or below a stock threshold, with recent sales");
        return app;
    }

    private static async Task<Results<Ok<SummaryResponse>, ValidationProblem>> Summary(
        ReportQueries queries, IOptions<ReportOptions> options, TimeProvider time, CancellationToken ct,
        DateOnly? from = null, DateOnly? to = null)
    {
        var (range, errors) = Parse(from, to, options.Value, time);
        if (range is null)
        {
            return TypedResults.ValidationProblem(errors!);
        }

        var zone = options.Value.Zone;
        var previous = range.Previous(zone);
        var (current, before) = await queries.SummaryAsync(range, previous, ct);
        return TypedResults.Ok(new SummaryResponse(
            RangeDto.Of(range, options.Value.TimeZone), RangeDto.Of(previous, options.Value.TimeZone), current, before));
    }

    private static async Task<Results<Ok<SalesByDayResponse>, ValidationProblem>> SalesByDay(
        ReportQueries queries, IOptions<ReportOptions> options, TimeProvider time, CancellationToken ct,
        DateOnly? from = null, DateOnly? to = null)
    {
        var (range, errors) = Parse(from, to, options.Value, time);
        if (range is null)
        {
            return TypedResults.ValidationProblem(errors!);
        }

        var days = await queries.SalesByDayAsync(range, options.Value.TimeZone, ct);
        return TypedResults.Ok(new SalesByDayResponse(RangeDto.Of(range, options.Value.TimeZone), days));
    }

    private static async Task<Results<Ok<TopProductsResponse>, ValidationProblem>> TopProducts(
        ReportQueries queries, IOptions<ReportOptions> options, TimeProvider time, CancellationToken ct,
        DateOnly? from = null, DateOnly? to = null, TopProductsOrder by = TopProductsOrder.NetSales, [Range(1, 50)] int limit = 10)
    {
        var (range, errors) = Parse(from, to, options.Value, time);
        if (range is null)
        {
            return TypedResults.ValidationProblem(errors!);
        }

        var items = await queries.TopProductsAsync(range, by, limit, ct);
        return TypedResults.Ok(new TopProductsResponse(RangeDto.Of(range, options.Value.TimeZone), by, items));
    }

    private static async Task<Results<Ok<OrdersByStatusResponse>, ValidationProblem>> OrdersByStatus(
        ReportQueries queries, IOptions<ReportOptions> options, TimeProvider time, CancellationToken ct,
        DateOnly? from = null, DateOnly? to = null)
    {
        var (range, errors) = Parse(from, to, options.Value, time);
        if (range is null)
        {
            return TypedResults.ValidationProblem(errors!);
        }

        var counts = await queries.OrdersByStatusAsync(range, ct);
        return TypedResults.Ok(new OrdersByStatusResponse(RangeDto.Of(range, options.Value.TimeZone), counts.Sum(c => c.Orders), counts));
    }

    private static async Task<Ok<LowStockResponse>> LowStock(
        ReportQueries queries, IOptions<ReportOptions> options, TimeProvider time, CancellationToken ct,
        [Range(0, 10_000)] int threshold = 5)
    {
        // "Last 30 days" = today and the 29 days before it, in the shop's time zone.
        var zone = options.Value.Zone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone).DateTime);
        var since = ReportRange.StartOfDayUtc(today.AddDays(-29), zone);
        var items = await queries.LowStockAsync(threshold, since, ct);
        return TypedResults.Ok(new LowStockResponse(threshold, options.Value.TimeZone, items));
    }

    private static (ReportRange? Range, Dictionary<string, string[]>? Errors) Parse(
        DateOnly? from, DateOnly? to, ReportOptions options, TimeProvider time) =>
        ReportRange.Parse(from, to, options.Zone, time.GetUtcNow());
}
