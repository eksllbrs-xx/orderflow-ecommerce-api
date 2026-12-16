using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Api.Infrastructure.Auth;
using OrderFlow.Api.Infrastructure.Payments;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Orders;

public sealed record ShipOrderRequest(
    [property: Required, StringLength(Order.CarrierMaxLength, MinimumLength = 1)] string Carrier,
    [property: Required, StringLength(Order.TrackingNumberMaxLength, MinimumLength = 1)] string TrackingNumber);

/// <summary>
/// Admin fulfilment (FR-13): ship and deliver paid orders, or refund one that has not shipped yet.
/// A move the state machine does not allow is a 400. Two admins acting on the same order at once
/// (e.g. one ships while the other refunds) are told apart by the order's Version token: one wins,
/// the other gets a 409.
/// </summary>
public static partial class FulfilmentEndpoints
{
    public static IEndpointRouteBuilder MapFulfilmentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/orders/{id:guid}")
            .WithTags("Fulfilment")
            .RequireAuthorization(AuthServiceCollectionExtensions.AdminOnlyPolicy);

        group.MapPost("/ship", Ship).WithSummary("Hand a paid order to a carrier, with its tracking number");
        group.MapPost("/deliver", Deliver).WithSummary("Mark a shipped order as delivered");
        group.MapPost("/refund", Refund).WithSummary("Refund a paid, not yet shipped order at the gateway and return its stock");
        return app;
    }

    private static Task<Results<Ok<OrderResponse>, NotFound, ProblemHttpResult>> Ship(
        Guid id, ShipOrderRequest request, ClaimsPrincipal user, OrderFlowDbContext db, TimeProvider time, CancellationToken ct) =>
        ChangeAsync(id, db, order => order.Ship(request.Carrier, request.TrackingNumber, Actor.Admin(user.GetUserId()), time.GetUtcNow().UtcDateTime), ct);

    private static Task<Results<Ok<OrderResponse>, NotFound, ProblemHttpResult>> Deliver(
        Guid id, ClaimsPrincipal user, OrderFlowDbContext db, TimeProvider time, CancellationToken ct) =>
        ChangeAsync(id, db, order => order.TransitionTo(OrderStatus.Delivered, Actor.Admin(user.GetUserId()), time.GetUtcNow().UtcDateTime), ct);

    private static async Task<Results<Ok<OrderResponse>, NotFound, ProblemHttpResult>> ChangeAsync(
        Guid id, OrderFlowDbContext db, Action<Order> change, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await OrderLocks.LockAsync(db, id, ct))
        {
            return TypedResults.NotFound();
        }

        var order = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == id, ct);
        change(order); // → 400 if the state machine does not allow it
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }

        await tx.CommitAsync(ct);
        return TypedResults.Ok(OrderResponse.From(order));
    }

    private static async Task<Results<Ok<OrderResponse>, NotFound, ProblemHttpResult>> Refund(
        Guid id, ClaimsPrincipal user, OrderFlowDbContext db, IPaymentGateway gateway, TimeProvider time,
        ILoggerFactory loggers, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await OrderLocks.LockAsync(db, id, ct)) // concurrent ship / refund calls queue here (ADR-009)
        {
            return TypedResults.NotFound();
        }

        var order = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == id, ct);
        order.TransitionTo(OrderStatus.Refunded, Actor.Admin(user.GetUserId()), time.GetUtcNow().UtcDateTime); // → 400 unless Paid
        try
        {
            // The row lock already makes concurrent changes wait; the Version check is a second guard.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict();
        }

        try
        {
            // Inside the transaction: if the gateway fails, nothing is saved and the admin can try again.
            // Refunds are idempotent at the gateway, so a retry never pays out twice.
            await gateway.RefundAsync(order.PaymentId!, ct);
        }
        catch (PaymentGatewayException ex)
        {
            LogRefundFailed(loggers.CreateLogger(typeof(FulfilmentEndpoints)), order.Id, ex);
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Payment provider unavailable",
                detail: "The refund was not made and the order is unchanged. Try again in a moment.");
        }

        // The goods never left the warehouse, so they can be sold again.
        await StockReservations.ReleaseAsync(db, order, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(OrderResponse.From(order));
    }

    private static ProblemHttpResult Conflict() =>
        TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Order changed",
            detail: "The order was changed at the same time by someone else. Reload it and try again.");

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund for order {OrderId} failed at the gateway; nothing was changed")]
    private static partial void LogRefundFailed(ILogger logger, Guid orderId, Exception exception);
}
