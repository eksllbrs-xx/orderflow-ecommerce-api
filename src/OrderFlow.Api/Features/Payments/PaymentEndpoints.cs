using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderFlow.Api.Data;
using OrderFlow.Api.Infrastructure.Auth;
using OrderFlow.Api.Infrastructure.Payments;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Payments;

public sealed record PaymentSessionResponse(Guid OrderId, string PaymentId, string CheckoutUrl, DateTime ExpiresUtc);

public sealed record WebhookAck(string Outcome);

public static class PaymentEndpoints
{
    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/orders/{id:guid}/payment", StartPayment)
            .WithTags("Payments")
            .RequireAuthorization(AuthServiceCollectionExtensions.CustomerOnlyPolicy)
            .WithSummary("Start paying for an unpaid order: returns the gateway's checkout URL. Safe to repeat.");

        app.MapPost("/api/payments/webhook", Webhook)
            .WithTags("Payments")
            .AllowAnonymous() // authenticated by its HMAC signature instead
            .WithSummary("Payment results from the gateway (signed with HMAC-SHA256)");
        return app;
    }

    private static async Task<Results<Ok<PaymentSessionResponse>, NotFound, ProblemHttpResult>> StartPayment(
        Guid id, ClaimsPrincipal user, OrderFlowDbContext db, IPaymentGateway gateway, TimeProvider time, CancellationToken ct)
    {
        var userId = user.GetUserId();
        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == id && o.CustomerId == userId, ct);
        if (order is null)
        {
            return TypedResults.NotFound();
        }

        if (order.Status != OrderStatus.PendingPayment)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Not awaiting payment",
                detail: $"The order is {order.Status}.");
        }

        if (order.PaymentId is not null)
        {
            return TypedResults.Ok(ToResponse(order)); // already started: same session again
        }

        if (order.ExpiresUtc <= time.GetUtcNow().UtcDateTime)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Payment window closed",
                detail: "The time to pay for this order has passed; its stock is being released.");
        }

        PaymentSession session;
        try
        {
            // Outside any transaction: no locks are held while waiting for the gateway.
            session = await gateway.CreatePaymentAsync(order.Id, order.Total, Order.Currency, order.ExpiresUtc, ct);
        }
        catch (PaymentGatewayException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Payment provider unavailable",
                detail: "Nothing was charged. Try again in a moment.");
        }

        order.AttachPayment(session.PaymentId, session.CheckoutUrl);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A parallel request attached the same payment (the gateway returns one payment per order),
            // or the order just expired. Read it again and answer from the current state.
            db.ChangeTracker.Clear();
            order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == id, ct);
            if (order.PaymentId != session.PaymentId || order.Status != OrderStatus.PendingPayment)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Order changed",
                    detail: $"The order is {order.Status}.");
            }
        }

        return TypedResults.Ok(ToResponse(order));
    }

    private static async Task<Results<Ok<WebhookAck>, ProblemHttpResult>> Webhook(
        HttpRequest request, PaymentWebhookProcessor processor, IOptions<PaymentsOptions> options,
        IOptions<JsonOptions> json, TimeProvider time, CancellationToken ct)
    {
        // The signature covers the exact bytes sent, so read the raw body rather than a re-serialized model.
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(ct);
        var settings = options.Value;
        if (!WebhookSignature.IsValid(settings.WebhookSecret, request.Headers[WebhookSignature.HeaderName], body,
                time.GetUtcNow(), TimeSpan.FromSeconds(settings.WebhookToleranceSeconds)))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid webhook signature");
        }

        PaymentEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<PaymentEvent>(body, json.Value.SerializerOptions);
        }
        catch (JsonException)
        {
            evt = null;
        }

        if (evt is not { Id.Length: > 0 and <= ProcessedWebhook.EventIdMaxLength, Type.Length: > 0 and <= ProcessedWebhook.TypeMaxLength, Data: not null })
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Malformed webhook event");
        }

        try
        {
            return TypedResults.Ok(new WebhookAck(await processor.ProcessAsync(evt, ct)));
        }
        catch (PaymentGatewayException)
        {
            // A late payment could not be refunded yet. Nothing was saved; a non-2xx makes the gateway retry.
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Try again later");
        }
    }

    private static PaymentSessionResponse ToResponse(Order order) =>
        new(order.Id, order.PaymentId!, order.CheckoutUrl!, order.ExpiresUtc);
}
