using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Api.Infrastructure;
using OrderFlow.Api.Infrastructure.Auth;
using OrderFlow.Domain.Cart;

namespace OrderFlow.Api.Features.Cart;

public sealed record SetCartItemRequest(int Quantity);

/// <param name="Available">False if the product was deactivated or has less stock than requested right now.</param>
public sealed record CartLineResponse(
    Guid ProductId, string Sku, string Name, decimal UnitPrice, int Quantity, decimal LineTotal, int StockOnHand, bool Available);

public sealed record CartResponse(IReadOnlyList<CartLineResponse> Items, decimal Subtotal, string Currency, bool CanCheckOut);

public static class CartEndpoints
{
    public static IEndpointRouteBuilder MapCartEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/cart").WithTags("Cart").RequireAuthorization(AuthServiceCollectionExtensions.CustomerOnlyPolicy);

        group.MapGet("/", Get).WithSummary("The signed-in customer's cart with current prices and availability");
        group.MapPut("/items/{productId:guid}", SetItem).WithSummary("Add a product or change its quantity (1–99)");
        group.MapDelete("/items/{productId:guid}", RemoveItem).WithSummary("Remove a product from the cart");
        group.MapDelete("/", Clear).WithSummary("Empty the cart");
        return app;
    }

    internal static async Task<CartResponse> LoadAsync(OrderFlowDbContext db, Guid userId, CancellationToken ct)
    {
        var lines = await (
            from c in db.CartItems.AsNoTracking()
            where c.UserId == userId
            join p in db.Products.AsNoTracking() on c.ProductId equals p.Id
            orderby p.Name
            select new CartLineResponse(p.Id, p.Sku, p.Name, p.Price, c.Quantity, p.Price * c.Quantity, p.StockOnHand,
                p.IsActive && p.StockOnHand >= c.Quantity))
            .ToListAsync(ct);

        return new CartResponse(lines, lines.Sum(l => l.LineTotal), "PHP", lines.Count > 0 && lines.All(l => l.Available));
    }

    private static Task<CartResponse> Get(ClaimsPrincipal user, OrderFlowDbContext db, CancellationToken ct) =>
        LoadAsync(db, user.GetUserId(), ct);

    private static async Task<Results<Ok<CartResponse>, NotFound<ProblemDetailsLite>, ProblemHttpResult>> SetItem(
        Guid productId, SetCartItemRequest request, ClaimsPrincipal user, OrderFlowDbContext db, TimeProvider time, CancellationToken ct)
    {
        CartItem.ValidateQuantity(request.Quantity); // → 400
        var userId = user.GetUserId();
        var now = time.GetUtcNow().UtcDateTime;

        if (!await db.Products.AnyAsync(p => p.Id == productId && p.IsActive, ct))
        {
            return TypedResults.NotFound(new ProblemDetailsLite("Product not found", "No active product has this id."));
        }

        var item = await db.CartItems.SingleOrDefaultAsync(c => c.UserId == userId && c.ProductId == productId, ct);
        if (item is null)
        {
            if (await db.CartItems.CountAsync(c => c.UserId == userId, ct) >= CartItem.MaxItems)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Cart is full",
                    detail: $"A cart can hold at most {CartItem.MaxItems} different products.");
            }

            db.CartItems.Add(new CartItem(userId, productId, request.Quantity, now));
        }
        else
        {
            item.SetQuantity(request.Quantity, now);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same product was added by a parallel request: set the quantity on that row instead.
            db.ChangeTracker.Clear();
            var existing = await db.CartItems.SingleAsync(c => c.UserId == userId && c.ProductId == productId, ct);
            existing.SetQuantity(request.Quantity, now);
            await db.SaveChangesAsync(ct);
        }

        return TypedResults.Ok(await LoadAsync(db, userId, ct));
    }

    private static async Task<NoContent> RemoveItem(Guid productId, ClaimsPrincipal user, OrderFlowDbContext db, CancellationToken ct)
    {
        var userId = user.GetUserId();
        await db.CartItems.Where(c => c.UserId == userId && c.ProductId == productId).ExecuteDeleteAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> Clear(ClaimsPrincipal user, OrderFlowDbContext db, CancellationToken ct)
    {
        var userId = user.GetUserId();
        await db.CartItems.Where(c => c.UserId == userId).ExecuteDeleteAsync(ct);
        return TypedResults.NoContent();
    }
}
