using OrderFlow.Domain.Errors;

namespace OrderFlow.Domain.Cart;

/// <summary>One product in a customer's cart. Primary key: (UserId, ProductId).</summary>
public sealed class CartItem
{
    public const int MaxQuantity = 99;
    public const int MaxItems = 50;

    // Required by EF Core.
    private CartItem()
    {
    }

    public CartItem(Guid userId, Guid productId, int quantity, DateTime nowUtc)
    {
        UserId = userId;
        ProductId = productId;
        SetQuantity(quantity, nowUtc);
    }

    public Guid UserId { get; private set; }

    public Guid ProductId { get; private set; }

    public int Quantity { get; private set; }

    public DateTime UpdatedUtc { get; private set; }

    public void SetQuantity(int quantity, DateTime nowUtc)
    {
        ValidateQuantity(quantity);
        Quantity = quantity;
        UpdatedUtc = nowUtc;
    }

    public static void ValidateQuantity(int quantity)
    {
        if (quantity is < 1 or > MaxQuantity)
        {
            throw new DomainValidationException("quantity", $"Quantity must be between 1 and {MaxQuantity}.");
        }
    }
}
