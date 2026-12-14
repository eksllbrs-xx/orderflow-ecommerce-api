using OrderFlow.Domain.Cart;
using OrderFlow.Domain.Errors;

namespace OrderFlow.UnitTests.Cart;

public class CartItemTests
{
    private static readonly DateTime Now = new(2027, 2, 1, 4, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1)]
    [InlineData(99)]
    public void Quantities_from_1_to_99_are_accepted(int quantity) =>
        Assert.Equal(quantity, new CartItem(Guid.NewGuid(), Guid.NewGuid(), quantity, Now).Quantity);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100)]
    public void Other_quantities_are_rejected(int quantity) =>
        Assert.Throws<DomainValidationException>(() => new CartItem(Guid.NewGuid(), Guid.NewGuid(), quantity, Now));

    [Fact]
    public void Changing_the_quantity_updates_the_timestamp()
    {
        var item = new CartItem(Guid.NewGuid(), Guid.NewGuid(), 1, Now);

        item.SetQuantity(5, Now.AddMinutes(3));

        Assert.Equal(5, item.Quantity);
        Assert.Equal(Now.AddMinutes(3), item.UpdatedUtc);
    }
}
