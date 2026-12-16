using OrderFlow.Domain.Cart;
using OrderFlow.Domain.Errors;

namespace OrderFlow.Domain.Orders;

/// <summary>Where to deliver an order. Copied onto the order at checkout.</summary>
public sealed record ShippingAddress(string FullName, string Line1, string City, string PostalCode, string Phone);

/// <summary>What the order should contain, with prices read at checkout.</summary>
public sealed record OrderLineInput(Guid ProductId, string Sku, string Name, decimal UnitPrice, int Quantity);

/// <summary>
/// A customer's order. Lines keep a snapshot of SKU, name and price taken at checkout, so later
/// catalog changes never alter an existing order. Every status change goes through the state
/// machine in <see cref="OrderStatusTransitions"/> and is recorded in <see cref="History"/>.
/// </summary>
public sealed class Order
{
    public const string Currency = "PHP";
    public const int ActorMaxLength = 60;
    public const int PaymentIdMaxLength = 64;
    public const int CheckoutUrlMaxLength = 300;
    public const int CarrierMaxLength = 40;
    public const int TrackingNumberMaxLength = 60;

    private readonly List<OrderLine> _lines = [];
    private readonly List<OrderStatusChange> _history = [];

    // Required by EF Core.
    private Order()
    {
        ShipTo = null!;
    }

    public Order(Guid customerId, ShippingAddress shipTo, IReadOnlyCollection<OrderLineInput> lines, DateTime nowUtc, TimeSpan paymentWindow)
    {
        ArgumentNullException.ThrowIfNull(shipTo);
        if (lines.Count == 0)
        {
            throw new DomainValidationException("cart", "The cart is empty.");
        }

        if (lines.Count > CartItem.MaxItems || lines.DistinctBy(l => l.ProductId).Count() != lines.Count)
        {
            throw new DomainValidationException("cart", $"An order has at most {CartItem.MaxItems} different products, each listed once.");
        }

        foreach (var line in lines)
        {
            CartItem.ValidateQuantity(line.Quantity);
        }

        Id = Guid.CreateVersion7(nowUtc);
        CustomerId = customerId;
        ShipTo = shipTo;
        CreatedUtc = nowUtc;
        ExpiresUtc = nowUtc + paymentWindow;
        Status = OrderStatus.PendingPayment;
        _lines.AddRange(lines.OrderBy(l => l.Sku, StringComparer.Ordinal)
            .Select(l => new OrderLine(Id, l.ProductId, l.Sku, l.Name, l.UnitPrice, l.Quantity)));
        Total = _lines.Sum(l => l.LineTotal);
        _history.Add(new OrderStatusChange(Id, null, OrderStatus.PendingPayment, Actor.Customer(customerId), nowUtc));
    }

    public Guid Id { get; private set; }

    public Guid CustomerId { get; private set; }

    public OrderStatus Status { get; private set; }

    public ShippingAddress ShipTo { get; private set; }

    public decimal Total { get; private set; }

    public DateTime CreatedUtc { get; private set; }

    /// <summary>An unpaid order expires at this time and its stock is returned.</summary>
    public DateTime ExpiresUtc { get; private set; }

    /// <summary>The payment at the gateway, once the customer has started paying.</summary>
    public string? PaymentId { get; private set; }

    /// <summary>The gateway's hosted payment page for <see cref="PaymentId"/>.</summary>
    public string? CheckoutUrl { get; private set; }

    /// <summary>
    /// Set when a payment arrived after the order had already stopped waiting for one (expired,
    /// cancelled or failed) and was therefore refunded automatically.
    /// </summary>
    public DateTime? LatePaymentRefundedUtc { get; private set; }

    /// <summary>Who carries the parcel, set when the order is shipped.</summary>
    public string? Carrier { get; private set; }

    /// <summary>The carrier's tracking number, set when the order is shipped.</summary>
    public string? TrackingNumber { get; private set; }

    /// <summary>Incremented by every change; an optimistic-concurrency token.</summary>
    public int Version { get; private set; }

    public IReadOnlyList<OrderLine> Lines => _lines;

    public IReadOnlyList<OrderStatusChange> History => _history;

    /// <summary>Moves the order to another status, if the state machine allows it.</summary>
    /// <param name="actor">Who made the change, e.g. <c>customer:…</c>, <c>admin:…</c> or <c>system:expiry</c>.</param>
    public void TransitionTo(OrderStatus to, string actor, DateTime nowUtc)
    {
        if (!OrderStatusTransitions.CanMove(Status, to))
        {
            throw new DomainValidationException("status", $"An order that is {Status} cannot become {to}.");
        }

        _history.Add(new OrderStatusChange(Id, Status, to, actor, nowUtc));
        Status = to;
        Version++;
    }

    /// <summary>Links the order to a payment session at the gateway. Repeating it with the same payment is a no-op.</summary>
    public void AttachPayment(string paymentId, string checkoutUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkoutUrl);
        if (Status != OrderStatus.PendingPayment)
        {
            throw new DomainValidationException("status", $"An order that is {Status} is not waiting for a payment.");
        }

        if (PaymentId == paymentId)
        {
            return;
        }

        if (PaymentId is not null)
        {
            throw new InvalidOperationException($"Order {Id} already has payment {PaymentId}.");
        }

        if (paymentId.Length > PaymentIdMaxLength || checkoutUrl.Length > CheckoutUrlMaxLength)
        {
            throw new ArgumentException("Payment id or checkout URL is too long.");
        }

        PaymentId = paymentId;
        CheckoutUrl = checkoutUrl;
        Version++;
    }

    /// <summary>The gateway reports that the payment went through.</summary>
    public void MarkPaid(string paymentId, DateTime nowUtc)
    {
        TransitionTo(OrderStatus.Paid, Actor.PaymentGateway, nowUtc);
        PaymentId ??= paymentId;
    }

    /// <summary>Hands a paid order to a carrier. Only a <see cref="OrderStatus.Paid"/> order can be shipped.</summary>
    public void Ship(string carrier, string trackingNumber, string actor, DateTime nowUtc)
    {
        if (!OrderStatusTransitions.CanMove(Status, OrderStatus.Shipped))
        {
            throw new DomainValidationException("status", $"An order that is {Status} cannot become {OrderStatus.Shipped}.");
        }

        carrier = carrier?.Trim() ?? string.Empty;
        trackingNumber = trackingNumber?.Trim() ?? string.Empty;
        var errors = new Dictionary<string, string[]>();
        if (carrier.Length is 0 or > CarrierMaxLength)
        {
            errors["carrier"] = [$"Carrier is required, at most {CarrierMaxLength} characters."];
        }

        if (trackingNumber.Length is 0 or > TrackingNumberMaxLength)
        {
            errors["trackingNumber"] = [$"Tracking number is required, at most {TrackingNumberMaxLength} characters."];
        }

        if (errors.Count > 0)
        {
            throw new DomainValidationException(errors);
        }

        TransitionTo(OrderStatus.Shipped, actor, nowUtc);
        Carrier = carrier;
        TrackingNumber = trackingNumber;
    }

    /// <summary>True if a successful payment for this order now has to be given back.</summary>
    public bool NeedsLatePaymentRefund =>
        LatePaymentRefundedUtc is null
        && Status is OrderStatus.Expired or OrderStatus.Cancelled or OrderStatus.PaymentFailed;

    /// <summary>Records that a payment which arrived too late was refunded. The order's status does not change.</summary>
    public void RecordLatePaymentRefund(DateTime nowUtc)
    {
        if (!NeedsLatePaymentRefund)
        {
            throw new InvalidOperationException($"Order {Id} ({Status}) has no late payment to refund.");
        }

        LatePaymentRefundedUtc = nowUtc;
        Version++;
    }
}

public sealed class OrderLine
{
    // Required by EF Core.
    private OrderLine()
    {
        Sku = Name = string.Empty;
    }

    internal OrderLine(Guid orderId, Guid productId, string sku, string name, decimal unitPrice, int quantity)
    {
        OrderId = orderId;
        ProductId = productId;
        Sku = sku;
        Name = name;
        UnitPrice = unitPrice;
        Quantity = quantity;
    }

    public Guid OrderId { get; private set; }

    public Guid ProductId { get; private set; }

    public string Sku { get; private set; }

    public string Name { get; private set; }

    public decimal UnitPrice { get; private set; }

    public int Quantity { get; private set; }

    public decimal LineTotal => UnitPrice * Quantity;
}

/// <summary>One entry in an order's history. <see cref="From"/> is null for the order being placed.</summary>
public sealed class OrderStatusChange
{
    // Required by EF Core.
    private OrderStatusChange()
    {
        Actor = string.Empty;
    }

    internal OrderStatusChange(Guid orderId, OrderStatus? from, OrderStatus to, string actor, DateTime atUtc)
    {
        OrderId = orderId;
        From = from;
        To = to;
        Actor = actor.Length > Order.ActorMaxLength ? actor[..Order.ActorMaxLength] : actor;
        AtUtc = atUtc;
    }

    /// <summary>Auto-increment, so changes keep their order even within one millisecond.</summary>
    public long Id { get; private set; }

    public Guid OrderId { get; private set; }

    public OrderStatus? From { get; private set; }

    public OrderStatus To { get; private set; }

    public string Actor { get; private set; }

    public DateTime AtUtc { get; private set; }
}

/// <summary>How actors are written in the order history.</summary>
public static class Actor
{
    public const string Expiry = "system:expiry";
    public const string PaymentGateway = "system:payment-gateway";

    public static string Customer(Guid userId) => $"customer:{userId}";

    public static string Admin(Guid userId) => $"admin:{userId}";
}
