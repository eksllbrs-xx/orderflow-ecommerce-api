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

    [Fact]
    public void Attaching_the_same_payment_twice_is_a_no_op_but_a_different_one_is_refused()
    {
        var order = NewOrder(Line("MUG-1", 100m, 1));

        order.AttachPayment("pay_1", "http://pay/1");
        var version = order.Version;
        order.AttachPayment("pay_1", "http://pay/1");

        Assert.Equal(version, order.Version);
        Assert.Equal("pay_1", order.PaymentId);
        Assert.Throws<InvalidOperationException>(() => order.AttachPayment("pay_2", "http://pay/2"));
    }

    [Fact]
    public void Only_an_order_waiting_for_payment_can_get_a_payment_session()
    {
        var order = NewOrder(Line("MUG-1", 100m, 1));
        order.TransitionTo(OrderStatus.Expired, Actor.Expiry, Now.AddMinutes(16));

        var error = Assert.Throws<DomainValidationException>(() => order.AttachPayment("pay_1", "http://pay/1"));
        Assert.Contains("status", error.Errors.Keys);
    }

    [Fact]
    public void Marking_paid_records_the_gateway_as_the_actor()
    {
        var order = NewOrder(Line("MUG-1", 100m, 1));

        order.MarkPaid("pay_1", Now.AddMinutes(2));

        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Equal("pay_1", order.PaymentId);
        Assert.Equal(Actor.PaymentGateway, order.History[^1].Actor);
    }

    [Theory]
    [InlineData(OrderStatus.Expired, true)]
    [InlineData(OrderStatus.Cancelled, true)]
    [InlineData(OrderStatus.PaymentFailed, true)]
    [InlineData(OrderStatus.PendingPayment, false)]
    [InlineData(OrderStatus.Paid, false)]
    public void A_payment_needs_refunding_only_when_the_order_stopped_waiting_for_it(OrderStatus status, bool needsRefund)
    {
        var order = NewOrder(Line("MUG-1", 100m, 1));
        if (status != OrderStatus.PendingPayment)
        {
            order.TransitionTo(status, Actor.Expiry, Now.AddMinutes(16));
        }

        Assert.Equal(needsRefund, order.NeedsLatePaymentRefund);
    }

    [Fact]
    public void A_late_payment_is_refunded_only_once()
    {
        var order = NewOrder(Line("MUG-1", 100m, 1));
        order.TransitionTo(OrderStatus.Expired, Actor.Expiry, Now.AddMinutes(16));

        order.RecordLatePaymentRefund(Now.AddMinutes(17));

        Assert.Equal(Now.AddMinutes(17), order.LatePaymentRefundedUtc);
        Assert.Equal(OrderStatus.Expired, order.Status);
        Assert.False(order.NeedsLatePaymentRefund);
        Assert.Throws<InvalidOperationException>(() => order.RecordLatePaymentRefund(Now.AddMinutes(18)));
    }

    private static Order PaidOrder()
    {
        var order = NewOrder(Line("MUG-1", 349.50m, 1));
        order.MarkPaid("pay_1", Now.AddMinutes(2));
        return order;
    }

    [Fact]
    public void Shipping_a_paid_order_records_the_carrier_tracking_number_and_who_shipped_it()
    {
        var order = PaidOrder();
        var admin = Actor.Admin(Guid.NewGuid());

        order.Ship("  LBC Express ", " 1234-5678 ", admin, Now.AddHours(1));

        Assert.Equal(OrderStatus.Shipped, order.Status);
        Assert.Equal(("LBC Express", "1234-5678"), (order.Carrier, order.TrackingNumber));
        Assert.Equal((OrderStatus.Paid, OrderStatus.Shipped, admin), (order.History[^1].From!.Value, order.History[^1].To, order.History[^1].Actor));
    }

    [Theory]
    [InlineData("", "1234", "carrier")]
    [InlineData("   ", "1234", "carrier")]
    [InlineData("LBC", "", "trackingNumber")]
    public void Shipping_needs_a_carrier_and_a_tracking_number(string carrier, string tracking, string field)
    {
        var order = PaidOrder();

        var error = Assert.Throws<DomainValidationException>(() => order.Ship(carrier, tracking, "admin:x", Now.AddHours(1)));

        Assert.Contains(field, error.Errors.Keys);
        Assert.Equal(OrderStatus.Paid, order.Status);
        Assert.Null(order.Carrier);
    }

    [Fact]
    public void Carrier_and_tracking_number_have_length_limits()
    {
        var order = PaidOrder();

        var error = Assert.Throws<DomainValidationException>(() => order.Ship(
            new string('c', Order.CarrierMaxLength + 1), new string('t', Order.TrackingNumberMaxLength + 1), "admin:x", Now.AddHours(1)));

        Assert.Equal(["carrier", "trackingNumber"], error.Errors.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_unpaid_order_cannot_be_shipped_and_the_status_error_comes_first()
    {
        var order = NewOrder(Line("MUG-1", 349.50m, 1));

        var error = Assert.Throws<DomainValidationException>(() => order.Ship("", "", "admin:x", Now.AddMinutes(1)));

        Assert.Equal(["status"], error.Errors.Keys);
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
    }

    [Fact]
    public void An_order_ships_only_once()
    {
        var order = PaidOrder();
        order.Ship("LBC", "1", "admin:x", Now.AddHours(1));

        Assert.Throws<DomainValidationException>(() => order.Ship("J&T", "2", "admin:x", Now.AddHours(2)));
        Assert.Equal(("LBC", "1"), (order.Carrier, order.TrackingNumber));
    }
}
