using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using FromHeaderAttribute = Microsoft.AspNetCore.Mvc.FromHeaderAttribute;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Api.Infrastructure.Auth;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Checkout;

public sealed record CheckoutRequest(ShippingAddressDto ShipTo);

public static class CheckoutEndpoints
{
    public static IEndpointRouteBuilder MapCheckoutEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/checkout", Checkout)
            .WithTags("Checkout")
            .RequireAuthorization(AuthServiceCollectionExtensions.CustomerOnlyPolicy)
            .WithSummary("Turn the cart into an order and reserve its stock. Requires an Idempotency-Key header.")
            .Produces<OrderResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesValidationProblem();
        return app;
    }

    private static async Task<IResult> Checkout(
        CheckoutRequest request,
        [FromHeader(Name = IdempotencyGate.HeaderName)] string? idempotencyKey,
        ClaimsPrincipal user,
        OrderFlowDbContext db,
        IdempotencyGate gate,
        IOptions<JsonOptions> json,
        IOptions<CheckoutOptions> options,
        TimeProvider time,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > IdempotencyRecord.KeyMaxLength)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [IdempotencyGate.HeaderName] = [$"Send an {IdempotencyGate.HeaderName} header (1–{IdempotencyRecord.KeyMaxLength} characters), for example a new UUID per checkout."],
            });
        }

        var userId = user.GetUserId();
        var serializer = json.Value.SerializerOptions;
        var entry = await gate.EnterAsync(userId, idempotencyKey, IdempotencyGate.Hash(request, serializer), ct);
        if (entry.Response is not null)
        {
            return entry.Response; // a repeat: replay, 409 in progress, or 422 key reused
        }

        var completed = false;
        try
        {
            var result = await PlaceOrderAsync(db, userId, request, entry.Claimed!, serializer, options.Value, time, ct);
            completed = result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status201Created };
            return result;
        }
        finally
        {
            if (!completed)
            {
                // Nothing was ordered: free the key so the customer can fix the cart and retry with it.
                db.ChangeTracker.Clear();
                await gate.ForgetAsync(userId, idempotencyKey, CancellationToken.None);
            }
        }
    }

    private static async Task<IResult> PlaceOrderAsync(
        OrderFlowDbContext db, Guid userId, CheckoutRequest request, IdempotencyRecord key,
        JsonSerializerOptions serializer, CheckoutOptions options, TimeProvider time, CancellationToken ct)
    {
        var cart = await (
            from c in db.CartItems.AsNoTracking()
            where c.UserId == userId
            join p in db.Products.AsNoTracking() on c.ProductId equals p.Id
            select new { c.ProductId, p.Sku, c.Quantity })
            .ToListAsync(ct);
        if (cart.Count == 0)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["cart"] = ["The cart is empty."] });
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // 1) Reserve stock: one conditional UPDATE per line, in product-id order (ADR-002).
        var shortSkus = await StockReservations.TryReserveAsync(db, cart.Select(c => (c.ProductId, c.Sku, c.Quantity)), ct);
        if (shortSkus.Count > 0)
        {
            await tx.RollbackAsync(ct);
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Not enough stock",
                detail: $"Not enough stock, or no longer sold: {string.Join(", ", shortSkus.Order(StringComparer.Ordinal))}. Nothing was reserved; update the cart and try again.",
                extensions: new Dictionary<string, object?> { ["unavailableSkus"] = shortSkus.Order(StringComparer.Ordinal).ToArray() });
        }

        // 2) Snapshot prices. Our UPDATEs hold row locks on these products until commit,
        //    so these are exactly the prices of the stock just reserved.
        var ids = cart.Select(c => c.ProductId).ToList();
        var products = await db.Products.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var order = new Order(userId, request.ShipTo.ToDomain(),
            [.. cart.Select(c => new OrderLineInput(c.ProductId, products[c.ProductId].Sku, products[c.ProductId].Name, products[c.ProductId].Price, c.Quantity))],
            now, TimeSpan.FromMinutes(options.PaymentWindowMinutes));
        db.Orders.Add(order);

        // 3) Empty the ordered items from the cart and store the response on the key, all in the same transaction.
        await db.CartItems.Where(c => c.UserId == userId && ids.Contains(c.ProductId)).ExecuteDeleteAsync(ct);
        var response = OrderResponse.From(order);
        var location = $"/api/orders/{order.Id}";
        db.IdempotencyKeys.Attach(key);
        key.Complete(StatusCodes.Status201Created, JsonSerializer.Serialize(response, serializer), location);

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.Created(location, response);
    }
}
