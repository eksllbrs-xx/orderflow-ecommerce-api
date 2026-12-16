using System.ComponentModel.DataAnnotations;
using OrderFlow.Domain.Orders;

namespace OrderFlow.Api.Features.Orders;

public sealed record ShippingAddressDto(
    [property: Required, StringLength(100, MinimumLength = 2)] string FullName,
    [property: Required, StringLength(200, MinimumLength = 3)] string Line1,
    [property: Required, StringLength(100, MinimumLength = 2)] string City,
    [property: Required, StringLength(20, MinimumLength = 3)] string PostalCode,
    [property: Required, Phone, StringLength(30)] string Phone)
{
    public ShippingAddress ToDomain() => new(FullName.Trim(), Line1.Trim(), City.Trim(), PostalCode.Trim(), Phone.Trim());

    public static ShippingAddressDto From(ShippingAddress a) => new(a.FullName, a.Line1, a.City, a.PostalCode, a.Phone);
}

public sealed record OrderLineResponse(Guid ProductId, string Sku, string Name, decimal UnitPrice, int Quantity, decimal LineTotal);

public sealed record OrderResponse(
    Guid Id, Guid CustomerId, OrderStatus Status, decimal Total, string Currency,
    DateTime CreatedUtc, DateTime ExpiresUtc, ShippingAddressDto ShipTo, IReadOnlyList<OrderLineResponse> Lines,
    string? PaymentId, string? CheckoutUrl, DateTime? LatePaymentRefundedUtc, string? Carrier, string? TrackingNumber)
{
    public static OrderResponse From(Order o) => new(
        o.Id, o.CustomerId, o.Status, o.Total, Order.Currency, o.CreatedUtc, o.ExpiresUtc, ShippingAddressDto.From(o.ShipTo),
        [.. o.Lines.Select(l => new OrderLineResponse(l.ProductId, l.Sku, l.Name, l.UnitPrice, l.Quantity, l.LineTotal))],
        o.PaymentId, o.CheckoutUrl, o.LatePaymentRefundedUtc, o.Carrier, o.TrackingNumber);
}

public sealed record OrderHistoryEntry(OrderStatus? From, OrderStatus To, string Actor, DateTime AtUtc);
