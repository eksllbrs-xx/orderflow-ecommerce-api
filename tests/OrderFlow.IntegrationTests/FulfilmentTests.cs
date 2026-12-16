using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Api.Infrastructure.Payments;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class FulfilmentTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> ShipAsync(HttpClient client, Guid orderId, string carrier = "LBC Express", string tracking = "LBC-0001") =>
        client.PostAsJsonAsync($"/api/orders/{orderId}/ship", new ShipOrderRequest(carrier, tracking), Ct);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, Guid orderId, string action) =>
        client.PostAsync($"/api/orders/{orderId}/{action}", null, Ct);

    /// <summary>A product with <paramref name="stock"/> items, and a paid order for <paramref name="quantity"/> of them.</summary>
    private async Task<(HttpClient Admin, HttpClient Customer, Guid ProductId, OrderResponse Order, string PaymentId)> PaidOrderAsync(
        int stock = 10, int quantity = 2)
    {
        var admin = await _factory.NewAdminAsync();
        var product = await admin.CreateProductAsync(stock: stock);
        var (customer, order, payment) = await _factory.OrderAndStartPaymentAsync(product.Id, quantity);
        await _factory.SimulatePaymentAsync(payment.PaymentId);
        await TestApi.WaitUntilAsync(async () => (await _factory.OrderAsync(order.Id)).Status == OrderStatus.Paid, "the order is paid");
        return (admin, customer, product.Id, order, payment.PaymentId);
    }

    // ---------- the happy path ----------

    [Fact]
    public async Task An_admin_ships_and_delivers_a_paid_order_and_the_customer_sees_the_tracking_number()
    {
        var (admin, customer, productId, order, _) = await PaidOrderAsync(stock: 10, quantity: 2);

        var shipped = await (await ShipAsync(admin, order.Id, "LBC Express", "LBC-778899")).ReadOrderAsync();
        var delivered = await (await PostAsync(admin, order.Id, "deliver")).ReadOrderAsync();

        Assert.Equal((OrderStatus.Shipped, "LBC Express", "LBC-778899"), (shipped.Status, shipped.Carrier, shipped.TrackingNumber));
        Assert.Equal(OrderStatus.Delivered, delivered.Status);
        var seen = await customer.GetFromJsonAsync<OrderResponse>($"/api/orders/{order.Id}", TestApi.Json, Ct);
        Assert.Equal((OrderStatus.Delivered, "LBC-778899"), (seen!.Status, seen.TrackingNumber));
        Assert.Equal(8, await _factory.StockOfAsync(productId)); // sold, not returned

        var history = (await customer.GetFromJsonAsync<List<OrderHistoryEntry>>($"/api/orders/{order.Id}/history", TestApi.Json, Ct))!;
        Assert.Equal(
            [OrderStatus.PendingPayment, OrderStatus.Paid, OrderStatus.Shipped, OrderStatus.Delivered],
            history.Select(h => h.To));
        Assert.All(history[^2..], h => Assert.StartsWith("admin:", h.Actor, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Refunding_a_paid_order_refunds_the_payment_at_the_gateway_and_returns_the_stock()
    {
        var (admin, customer, productId, order, paymentId) = await PaidOrderAsync(stock: 10, quantity: 3);
        Assert.Equal(7, await _factory.StockOfAsync(productId));

        var refunded = await (await PostAsync(admin, order.Id, "refund")).ReadOrderAsync();

        Assert.Equal(OrderStatus.Refunded, refunded.Status);
        Assert.Equal("Refunded", (await _factory.GetFakePayPaymentAsync(paymentId)).GetProperty("status").GetString());
        Assert.Equal(10, await _factory.StockOfAsync(productId));
        var history = await customer.GetFromJsonAsync<List<OrderHistoryEntry>>($"/api/orders/{order.Id}/history", TestApi.Json, Ct);
        Assert.Equal((OrderStatus.Paid, OrderStatus.Refunded), (history![^1].From!.Value, history[^1].To));
        Assert.StartsWith("admin:", history[^1].Actor, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_gateways_refund_webhook_is_acknowledged_and_changes_nothing_more()
    {
        var (admin, _, productId, order, _) = await PaidOrderAsync(stock: 10, quantity: 1);
        var answeredBefore = _factory.Webhooks.Responses.Count;

        (await PostAsync(admin, order.Id, "refund")).EnsureSuccessStatusCode();
        await TestApi.WaitUntilAsync(() => Task.FromResult(_factory.Webhooks.Responses.Count > answeredBefore), "FakePay's refund webhook was answered");

        var answer = _factory.Webhooks.Responses.Last();
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Contains("ignored: order is Refunded", answer.Body, StringComparison.Ordinal);
        Assert.Equal(10, await _factory.StockOfAsync(productId)); // returned once, not twice
    }

    // ---------- rules ----------

    [Fact]
    public async Task Only_admins_can_ship_deliver_or_refund()
    {
        var (_, customer, _, order, _) = await PaidOrderAsync();
        var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await ShipAsync(customer, order.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(customer, order.Id, "deliver")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(customer, order.Id, "refund")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(anonymous, order.Id, "refund")).StatusCode);
        Assert.Equal(OrderStatus.Paid, (await _factory.OrderAsync(order.Id)).Status);
    }

    [Fact]
    public async Task Moves_the_state_machine_does_not_allow_are_rejected_with_400()
    {
        var admin = await _factory.NewAdminAsync();
        var product = await admin.CreateProductAsync(stock: 10);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 1);
        var unpaid = await (await customer.CheckoutAsync()).ReadOrderAsync();
        var (_, _, _, paid, _) = await PaidOrderAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await ShipAsync(admin, unpaid.Id)).StatusCode);    // not paid yet
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(admin, unpaid.Id, "refund")).StatusCode); // nothing to refund
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(admin, paid.Id, "deliver")).StatusCode);  // not shipped yet

        (await ShipAsync(admin, paid.Id)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(admin, paid.Id, "refund")).StatusCode);   // already on its way
        Assert.Equal(HttpStatusCode.BadRequest, (await ShipAsync(admin, paid.Id)).StatusCode);              // ships once

        Assert.Equal(OrderStatus.PendingPayment, (await _factory.OrderAsync(unpaid.Id)).Status);
        Assert.Equal(OrderStatus.Shipped, (await _factory.OrderAsync(paid.Id)).Status);
    }

    [Fact]
    public async Task Shipping_without_a_tracking_number_is_a_validation_error()
    {
        var (admin, _, _, order, _) = await PaidOrderAsync();

        var response = await ShipAsync(admin, order.Id, "LBC Express", "");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("trackingNumber", await response.Content.ReadAsStringAsync(Ct), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OrderStatus.Paid, (await _factory.OrderAsync(order.Id)).Status);
    }

    [Fact]
    public async Task An_unknown_order_is_404()
    {
        var admin = await _factory.NewAdminAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await ShipAsync(admin, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(admin, Guid.NewGuid(), "deliver")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(admin, Guid.NewGuid(), "refund")).StatusCode);
    }

    // ---------- failures and races ----------

    [Fact]
    public async Task If_the_gateway_fails_the_refund_nothing_changes_and_the_admin_can_retry()
    {
        var (_, _, productId, order, paymentId) = await PaidOrderAsync(stock: 10, quantity: 2);
        using var broken = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IPaymentGateway, FailingGateway>()));
        var brokenAdmin = broken.CreateClient();
        brokenAdmin.DefaultRequestHeaders.Authorization = (await _factory.NewAdminAsync()).DefaultRequestHeaders.Authorization;

        var failed = await PostAsync(brokenAdmin, order.Id, "refund");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(OrderStatus.Paid, (await _factory.OrderAsync(order.Id)).Status);
        Assert.DoesNotContain((await _factory.OrderAsync(order.Id)).History, h => h.To == OrderStatus.Refunded);
        Assert.Equal(8, await _factory.StockOfAsync(productId));
        Assert.Equal("Succeeded", (await _factory.GetFakePayPaymentAsync(paymentId)).GetProperty("status").GetString());

        var retried = await (await PostAsync(await _factory.NewAdminAsync(), order.Id, "refund")).ReadOrderAsync();
        Assert.Equal(OrderStatus.Refunded, retried.Status);
        Assert.Equal(10, await _factory.StockOfAsync(productId));
    }

    [Fact]
    public async Task Simultaneous_refunds_return_the_stock_once()
    {
        var (_, _, productId, order, _) = await PaidOrderAsync(stock: 10, quantity: 4);
        var admins = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _factory.NewAdminAsync()));

        var responses = await Task.WhenAll(admins.Select(a => PostAsync(a, order.Id, "refund")));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK),
            r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.BadRequest }));
        Assert.Equal(10, await _factory.StockOfAsync(productId));
        Assert.Single((await _factory.OrderAsync(order.Id)).History, h => h.To == OrderStatus.Refunded);
    }

    [Fact]
    public async Task When_ship_and_refund_race_exactly_one_wins_and_stock_and_payment_agree()
    {
        for (var round = 0; round < 5; round++)
        {
            var (admin, _, productId, order, paymentId) = await PaidOrderAsync(stock: 10, quantity: 2);
            var other = await _factory.NewAdminAsync();

            var results = await Task.WhenAll(ShipAsync(admin, order.Id), PostAsync(other, order.Id, "refund"));

            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            var stored = await _factory.OrderAsync(order.Id);
            var payment = (await _factory.GetFakePayPaymentAsync(paymentId)).GetProperty("status").GetString();
            var stock = await _factory.StockOfAsync(productId);
            if (stored.Status == OrderStatus.Shipped)
            {
                Assert.Equal(("Succeeded", 8), (payment, stock)); // shipped: money kept, goods gone
            }
            else
            {
                Assert.Equal((OrderStatus.Refunded, "Refunded", 10), (stored.Status, payment, stock));
            }
        }
    }

    public void Dispose() => _factory.Dispose();

    private sealed class FailingGateway : IPaymentGateway
    {
        public Task<PaymentSession> CreatePaymentAsync(Guid orderId, decimal amount, string currency, DateTime expiresUtc, CancellationToken ct) =>
            throw new PaymentGatewayException("gateway down (test)");

        public Task RefundAsync(string paymentId, CancellationToken ct) => throw new PaymentGatewayException("gateway down (test)");
    }
}
