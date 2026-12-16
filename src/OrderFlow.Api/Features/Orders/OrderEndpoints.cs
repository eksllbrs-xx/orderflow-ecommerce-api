using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Api.Infrastructure;
using OrderFlow.Api.Infrastructure.Auth;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Orders;

public static class OrderEndpoints
{
    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/orders").WithTags("Orders").RequireAuthorization();

        group.MapGet("/", List).WithSummary("Own orders (customer) or all orders (admin), newest first");
        group.MapGet("/{id:guid}", Get).WithSummary("One order");
        group.MapGet("/{id:guid}/history", History).WithSummary("Every status change: from, to, who and when");
        group.MapPost("/{id:guid}/cancel", Cancel).WithSummary("Cancel an unpaid order and return its stock");
        return app;
    }

    private static async Task<PagedResponse<OrderResponse>> List(
        ClaimsPrincipal user, OrderFlowDbContext db, CancellationToken ct,
        OrderStatus? status = null, [Range(1, 10_000)] int page = 1, [Range(1, 100)] int pageSize = 20)
    {
        var query = VisibleTo(user, db);
        if (status is { } s)
        {
            query = query.Where(o => o.Status == s);
        }

        var total = await query.CountAsync(ct);
        var orders = await query.Include(o => o.Lines)
            .OrderByDescending(o => o.CreatedUtc).ThenBy(o => o.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .AsSplitQuery()
            .ToListAsync(ct);
        return new PagedResponse<OrderResponse>([.. orders.Select(OrderResponse.From)], page, pageSize, total);
    }

    private static async Task<Results<Ok<OrderResponse>, NotFound>> Get(Guid id, ClaimsPrincipal user, OrderFlowDbContext db, CancellationToken ct)
    {
        var order = await VisibleTo(user, db).Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, ct);
        return order is null ? TypedResults.NotFound() : TypedResults.Ok(OrderResponse.From(order));
    }

    private static async Task<Results<Ok<List<OrderHistoryEntry>>, NotFound>> History(
        Guid id, ClaimsPrincipal user, OrderFlowDbContext db, CancellationToken ct)
    {
        var order = await VisibleTo(user, db).Include(o => o.History).SingleOrDefaultAsync(o => o.Id == id, ct);
        return order is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(order.History.OrderBy(h => h.Id).Select(h => new OrderHistoryEntry(h.From, h.To, h.Actor, h.AtUtc)).ToList());
    }

    private static async Task<Results<Ok<OrderResponse>, NotFound, ProblemHttpResult>> Cancel(
        Guid id, ClaimsPrincipal user, OrderFlowDbContext db, TimeProvider time, CancellationToken ct)
    {
        if (!await VisibleTo(user, db).AnyAsync(o => o.Id == id, ct))
        {
            return TypedResults.NotFound(); // also for other customers' orders
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await OrderLocks.LockAsync(db, id, ct); // concurrent changes to this order wait here (ADR-009)
        var order = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == id, ct);
        var actor = user.IsAdmin() ? Actor.Admin(user.GetUserId()) : Actor.Customer(user.GetUserId());
        order.TransitionTo(OrderStatus.Cancelled, actor, time.GetUtcNow().UtcDateTime); // → 400 unless PendingPayment

        try
        {
            // Saved first: if a payment or another cancel changed the order meanwhile, the Version check
            // fails here and the stock is not returned twice.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Order changed",
                detail: "The order was changed at the same time (for example, it was just paid). Reload it and try again.");
        }

        await StockReservations.ReleaseAsync(db, order, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(OrderResponse.From(order));
    }

    private static IQueryable<Order> VisibleTo(ClaimsPrincipal user, OrderFlowDbContext db)
    {
        var orders = db.Orders.AsNoTracking();
        if (user.IsAdmin())
        {
            return orders;
        }

        var userId = user.GetUserId();
        return orders.Where(o => o.CustomerId == userId);
    }
}
