using OrderFlow.Domain.Errors;
using OrderFlow.Domain.Orders;

namespace OrderFlow.UnitTests.Orders;

public class OrderTests
{
    private static readonly DateTime Now = new(2027, 2, 1, 4, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly ShippingAddress Address = new("Ana Cruz", "12 Mabini St", "Quezon City", "1100", "+639171234567");

    private static OrderLineInput Line(string sku, decimal price, int quantity) => new(Guid.NewGuid(), sku, $"Product {sku}", price, quantity);

    private static Order NewOrder(params OrderLineInput[] lines) => new(Customer, Address, lines, Now, TimeSpan.FromMinutes(15));

    [Fact]
    public void A_new_order_waits_for_payment_with_a_price_snapshot_and_total()
    {
        var order = NewOrder(Line("MUG-1", 349.50m, 2), Line("PLATE-1", 120.25m, 3));

        Assert.Equal(OrderStatus.PendingPayment, order.Status);
        Assert.Equal((349.50m * 2) + (120.25m * 3), order.Total);
        Assert.Equal(Now.AddMinutes(15), order.ExpiresUtc);
        Assert.Equal(["MUG-1", "PLATE-1"], order.Lines.Select(l => l.Sku));
        Assert.All(order.Lines, l => Assert.Equal(order.Id, l.OrderId));
        var placed = Assert.Single(order.History);
        Assert.Null(placed.From);
        Assert.Equal(OrderStatus.PendingPayment, placed.To);
        Assert.Equal(Actor.Customer(Customer), placed.Actor);
    }

    [Fact]
    public void An_empty_order_is_rejected()
    {
        var error = Assert.Throws<DomainValidationException>(() => NewOrder());
        Assert.Contains("cart", error.Errors.Keys);
    }

    [Fact]
    public void The_same_product_cannot_appear_twice()
    {
        var line = Line("MUG-1", 10m, 1);
        Assert.Throws<DomainValidationException>(() => NewOrder(line, line with { Quantity = 2 }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void Line_quantities_must_be_between_1_and_99(int quantity) =>
        Assert.Throws<DomainValidationException>(() => NewOrder(Line("MUG-1", 10m, quantity)));

    [Fact]
    public void Allowed_transitions_are_recorded_in_the_history()
    {
        var order = NewOrder(Line("MUG-1", 10m, 1));
        var admin = Actor.Admin(Guid.NewGuid());

        order.TransitionTo(OrderStatus.Paid, Actor.PaymentGateway, Now.AddMinutes(2));
        order.TransitionTo(OrderStatus.Shipped, admin, Now.AddDays(1));

        Assert.Equal(OrderStatus.Shipped, order.Status);
        Assert.Equal(2, order.Version);
        Assert.Equal(
            [(null, OrderStatus.PendingPayment), (OrderStatus.PendingPayment, OrderStatus.Paid), (OrderStatus.Paid, OrderStatus.Shipped)],
            order.History.Select(h => (h.From, h.To)));
        Assert.Equal(admin, order.History[^1].Actor);
    }

    [Fact]
    public void Forbidden_transitions_throw_and_change_nothing()
    {
        var order = NewOrder(Line("MUG-1", 10m, 1));
        order.TransitionTo(OrderStatus.Cancelled, Actor.Customer(Customer), Now);

        var error = Assert.Throws<DomainValidationException>(() => order.TransitionTo(OrderStatus.Paid, Actor.PaymentGateway, Now));

        Assert.Contains("status", error.Errors.Keys);
        Assert.Equal(OrderStatus.Cancelled, order.Status);
        Assert.Equal(2, order.History.Count);
    }
}
