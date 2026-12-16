extern alias fakepay;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class PaymentTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> ProductAsync(int stock = 10) => (await (await _factory.NewAdminAsync()).CreateProductAsync(stock: stock)).Id;

    private static Task WaitForStatusAsync(OrderFlowApiFactory factory, Guid orderId, OrderStatus status) =>
        TestApi.WaitUntilAsync(async () => (await factory.OrderAsync(orderId)).Status == status, $"order {orderId} is {status}");

    // ---------- the happy path ----------

    [Fact]
    public async Task Paying_at_the_gateway_marks_the_order_paid_and_keeps_its_stock_reserved()
    {
        var productId = await ProductAsync(stock: 10);
        var (customer, order, payment) = await _factory.OrderAndStartPaymentAsync(productId, quantity: 3);

        Assert.StartsWith($"{FakePayFactory.BaseUrl}/pay/", payment.CheckoutUrl, StringComparison.Ordinal);
        Assert.Equal("Pending", (await _factory.GetFakePayPaymentAsync(payment.PaymentId)).GetProperty("status").GetString());

        var simulate = await _factory.SimulatePaymentAsync(payment.PaymentId);
        await WaitForStatusAsync(_factory, order.Id, OrderStatus.Paid);

        Assert.Equal(HttpStatusCode.OK, simulate.StatusCode);
        var paid = await customer.GetFromJsonAsync<OrderResponse>($"/api/orders/{order.Id}", TestApi.Json, Ct);
        Assert.Equal(payment.PaymentId, paid!.PaymentId);
        Assert.Equal(7, await _factory.StockOfAsync(productId)); // still taken: it was sold
        var history = await customer.GetFromJsonAsync<List<OrderHistoryEntry>>($"/api/orders/{order.Id}/history", TestApi.Json, Ct);
        Assert.Equal((OrderStatus.PendingPayment, OrderStatus.Paid, Actor.PaymentGateway), (history![^1].From!.Value, history[^1].To, history[^1].Actor));
    }

    [Fact]
    public async Task Starting_payment_again_returns_the_same_session_even_when_requests_race()
    {
        var productId = await ProductAsync();
        var (customer, order, first) = await _factory.OrderAndStartPaymentAsync(productId);

        var again = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => customer.StartPaymentAsync(order.Id)));

        Assert.All(again, s => Assert.Equal((first.PaymentId, first.CheckoutUrl), (s.PaymentId, s.CheckoutUrl)));
    }

    [Fact]
    public async Task Parallel_first_requests_create_one_payment_at_the_gateway()
    {
        var productId = await ProductAsync();
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(productId, 1);
        var order = await (await customer.CheckoutAsync()).ReadOrderAsync();

        var sessions = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => customer.PostAsync($"/api/orders/{order.Id}/payment", null, Ct)));
        var ids = new HashSet<string>();
        foreach (var response in sessions.Where(r => r.IsSuccessStatusCode))
        {
            ids.Add((await response.Content.ReadFromJsonAsync<Api.Features.Payments.PaymentSessionResponse>(TestApi.Json, Ct))!.PaymentId);
        }

        Assert.Single(ids);
        Assert.Equal(ids.Single(), (await _factory.OrderAsync(order.Id)).PaymentId);
    }

    [Fact]
    public async Task A_declined_payment_fails_the_order_and_returns_its_stock()
    {
        var productId = await ProductAsync(stock: 10);
        var (_, order, payment) = await _factory.OrderAndStartPaymentAsync(productId, quantity: 4);

        await _factory.SimulatePaymentAsync(payment.PaymentId, "Failed");
        await WaitForStatusAsync(_factory, order.Id, OrderStatus.PaymentFailed);

        Assert.Equal(10, await _factory.StockOfAsync(productId));
    }

    [Fact]
    public async Task Only_the_owner_can_start_paying_and_only_while_the_order_is_unpaid()
    {
        var productId = await ProductAsync();
        var (owner, order, payment) = await _factory.OrderAndStartPaymentAsync(productId);
        var stranger = await _factory.NewCustomerAsync();
        var admin = await _factory.NewAdminAsync();

        var byStranger = await stranger.PostAsync($"/api/orders/{order.Id}/payment", null, Ct);
        var byAdmin = await admin.PostAsync($"/api/orders/{order.Id}/payment", null, Ct);
        await _factory.SimulatePaymentAsync(payment.PaymentId);
        await WaitForStatusAsync(_factory, order.Id, OrderStatus.Paid);
        var afterPaid = await owner.PostAsync($"/api/orders/{order.Id}/payment", null, Ct);

        Assert.Equal(HttpStatusCode.NotFound, byStranger.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, byAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, afterPaid.StatusCode);
    }

    [Fact]
    public async Task If_the_gateway_refuses_the_order_stays_unpaid_and_can_try_again()
    {
        using var factory = new OrderFlowApiFactory(containers, new Dictionary<string, string?> { ["Payments:ApiKey"] = "wrong-api-key-0123456789" });
        var product = await (await factory.NewAdminAsync()).CreateProductAsync();
        var customer = await factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 1);
        var order = await (await customer.CheckoutAsync()).ReadOrderAsync();

        var response = await customer.PostAsync($"/api/orders/{order.Id}/payment", null, Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var stored = await factory.OrderAsync(order.Id);
        Assert.Equal((OrderStatus.PendingPayment, null), (stored.Status, stored.PaymentId));
    }

    // ---------- delivery: duplicates and retries (ADR-004) ----------

    [Fact]
    public async Task A_webhook_delivered_twice_is_applied_once()
    {
        using var factory = new OrderFlowApiFactory(containers, fakePaySettings: new Dictionary<string, string?> { ["FakePay:DuplicateDeliveries"] = "true" });
        var product = await (await factory.NewAdminAsync()).CreateProductAsync();
        var (_, order, payment) = await factory.OrderAndStartPaymentAsync(product.Id);

        await factory.SimulatePaymentAsync(payment.PaymentId);
        await TestApi.WaitUntilAsync(() => Task.FromResult(factory.Webhooks.Responses.Count == 2), "both deliveries were answered");

        Assert.Equal(["{\"outcome\":\"paid\"}", "{\"outcome\":\"duplicate\"}"], factory.Webhooks.Responses.Select(r => r.Body));
        Assert.All(factory.Webhooks.Responses, r => Assert.Equal(HttpStatusCode.OK, r.Status)); // so the gateway stops retrying
        var stored = await factory.OrderAsync(order.Id);
        Assert.Single(stored.History, h => h.To == OrderStatus.Paid);
        Assert.Equal(1, await factory.QueryDbAsync(db => db.ProcessedWebhooks.CountAsync(Ct)));
    }

    [Fact]
    public async Task The_gateway_retries_until_the_shop_accepts_the_webhook()
    {
        var productId = await ProductAsync();
        var (_, order, payment) = await _factory.OrderAndStartPaymentAsync(productId);
        _factory.Webhooks.FailNext(3); // the shop is "down" for three attempts

        await _factory.SimulatePaymentAsync(payment.PaymentId);
        await WaitForStatusAsync(_factory, order.Id, OrderStatus.Paid);

        Assert.Equal(4, _factory.Webhooks.Attempts);
    }

    // ---------- signature checks ----------

    private static string Event(Guid reference, string type = "payment.succeeded", string id = "evt_manual_1", decimal amount = 100m) =>
        JsonSerializer.Serialize(new
        {
            id,
            type,
            createdAt = "2027-01-01T00:00:00Z",
            data = new { paymentId = "pay_x", reference = reference.ToString(), amount, currency = "PHP" },
        });

    private async Task<HttpResponseMessage> PostWebhookAsync(string body, string? signature)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments/webhook")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (signature is not null)
        {
            request.Headers.Add("FakePay-Signature", signature);
        }

        return await _factory.CreateClient().SendAsync(request, Ct);
    }

    private long Now => _factory.Time.GetUtcNow().ToUnixTimeSeconds();

    [Fact]
    public async Task Webhooks_without_a_valid_fresh_signature_are_rejected()
    {
        var body = Event(Guid.NewGuid());
        string Sign(string secret, long t, string b) => fakepay::OrderFlow.FakePay.Payments.WebhookSigner.Sign(secret, t, b);

        var unsigned = await PostWebhookAsync(body, null);
        var wrongSecret = await PostWebhookAsync(body, Sign("some-other-secret-0123456789", Now, body));
        var stale = await PostWebhookAsync(body, Sign(FakePayFactory.WebhookSecret, Now - 301, body));
        var tampered = await PostWebhookAsync(body.Replace("100", "1", StringComparison.Ordinal), Sign(FakePayFactory.WebhookSecret, Now, body));
        var garbage = await PostWebhookAsync(body, "t=abc,v1=zz");
        var valid = await PostWebhookAsync(body, Sign(FakePayFactory.WebhookSecret, Now, body));

        Assert.Equal(
            [HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.OK],
            new[] { unsigned, wrongSecret, stale, tampered, garbage, valid }.Select(r => r.StatusCode));
        Assert.Equal("{\"outcome\":\"ignored: unknown order\"}", await valid.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_signed_payment_for_the_wrong_amount_does_not_mark_the_order_paid()
    {
        var productId = await ProductAsync();
        var (_, order, _) = await _factory.OrderAndStartPaymentAsync(productId);
        var body = Event(order.Id, amount: order.Total - 1);

        var response = await PostWebhookAsync(body, fakepay::OrderFlow.FakePay.Payments.WebhookSigner.Sign(FakePayFactory.WebhookSecret, Now, body));

        Assert.Equal("{\"outcome\":\"ignored: amount mismatch\"}", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(OrderStatus.PendingPayment, (await _factory.OrderAsync(order.Id)).Status);
    }

    // ---------- payments that arrive too late (FR-12) ----------

    [Fact]
    public async Task A_payment_that_arrives_after_expiry_is_refunded_automatically()
    {
        var productId = await ProductAsync(stock: 10);
        var (_, order, payment) = await _factory.OrderAndStartPaymentAsync(productId, quantity: 2);
        _factory.Webhooks.Hold(); // the shop can't receive webhooks for a while

        await _factory.SimulatePaymentAsync(payment.PaymentId); // paid in time...
        await TestApi.WaitUntilAsync(() => Task.FromResult(_factory.Webhooks.Attempts > 0), "FakePay tried to deliver");
        _factory.Time.Advance(TimeSpan.FromMinutes(16));
        var expiry = await _factory.RunExpiryAsync(); // ...but the order expires before the shop hears about it
        _factory.Webhooks.Release();
        await TestApi.WaitUntilAsync(async () => (await _factory.OrderAsync(order.Id)).LatePaymentRefundedUtc is not null, "the late payment was refunded");

        Assert.Equal(1, expiry.OrdersExpired);
        Assert.Equal(OrderStatus.Expired, (await _factory.OrderAsync(order.Id)).Status);
        Assert.Equal("Refunded", (await _factory.GetFakePayPaymentAsync(payment.PaymentId)).GetProperty("status").GetString());
        Assert.Equal(10, await _factory.StockOfAsync(productId)); // returned once, by the expiry
    }

    [Fact]
    public async Task When_expiry_and_payments_race_every_order_ends_paid_or_refunded_and_stock_adds_up()
    {
        const int Orders = 12;
        var productId = await ProductAsync(stock: Orders);
        var placed = new List<(OrderResponse Order, string PaymentId)>();
        for (var i = 0; i < Orders; i++)
        {
            var (_, order, payment) = await _factory.OrderAndStartPaymentAsync(productId);
            placed.Add((order, payment.PaymentId));
        }

        _factory.Webhooks.Hold();
        foreach (var (_, paymentId) in placed)
        {
            (await _factory.SimulatePaymentAsync(paymentId)).EnsureSuccessStatusCode();
        }

        _factory.Time.Advance(TimeSpan.FromMinutes(16));
        _factory.Webhooks.Release(); // webhooks and the expiry worker now race for the same orders
        var expiry = await _factory.RunExpiryAsync();
        await TestApi.WaitUntilAsync(async () => (await Task.WhenAll(placed.Select(p => _factory.OrderAsync(p.Order.Id))))
            .All(o => o.Status == OrderStatus.Paid || o.LatePaymentRefundedUtc is not null), "every payment was applied", 30);

        var final = await Task.WhenAll(placed.Select(p => _factory.OrderAsync(p.Order.Id)));
        var paid = final.Count(o => o.Status == OrderStatus.Paid);
        var refunded = final.Count(o => o.Status == OrderStatus.Expired && o.LatePaymentRefundedUtc is not null);
        Assert.Equal(Orders, paid + refunded);
        Assert.Equal(expiry.OrdersExpired, refunded);
        Assert.Equal(Orders - paid, await _factory.StockOfAsync(productId)); // stock went back exactly for the expired ones
        foreach (var (order, paymentId) in placed)
        {
            var expected = final.Single(o => o.Id == order.Id).Status == OrderStatus.Paid ? "Succeeded" : "Refunded";
            Assert.Equal(expected, (await _factory.GetFakePayPaymentAsync(paymentId)).GetProperty("status").GetString());
        }
    }

    public void Dispose() => _factory.Dispose();
}
