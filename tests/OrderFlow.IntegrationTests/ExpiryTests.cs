using System.Net;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Data;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class ExpiryTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(HttpClient Customer, Guid OrderId)> PlaceOrderAsync(Guid productId, int quantity)
    {
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(productId, quantity);
        return (customer, (await (await customer.CheckoutAsync()).ReadOrderAsync()).Id);
    }

    [Fact]
    public async Task Unpaid_orders_expire_after_the_payment_window_and_return_their_stock()
    {
        var productId = (await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 10)).Id;
        var (customer, early) = await PlaceOrderAsync(productId, 3);
        _factory.Time.Advance(TimeSpan.FromMinutes(10));
        var (_, late) = await PlaceOrderAsync(productId, 2);

        _factory.Time.Advance(TimeSpan.FromMinutes(6)); // early: 16 min old, late: 6 min old
        var run = await _factory.RunExpiryAsync();

        Assert.Equal(1, run.OrdersExpired);
        var expired = await _factory.OrderAsync(early);
        Assert.Equal(OrderStatus.Expired, expired.Status);
        Assert.Equal(Actor.Expiry, expired.History.OrderBy(h => h.Id).Last().Actor);
        Assert.Equal(OrderStatus.PendingPayment, (await _factory.OrderAsync(late)).Status);
        Assert.Equal(10 - 2, await _factory.StockOfAsync(productId));
        Assert.Equal(HttpStatusCode.Conflict, (await customer.PostAsync($"/api/orders/{early}/payment", null, Ct)).StatusCode);
        Assert.Equal(0, (await _factory.RunExpiryAsync()).OrdersExpired); // nothing left to do; stock not returned twice
        Assert.Equal(10 - 2, await _factory.StockOfAsync(productId));
    }

    [Fact]
    public async Task Paid_and_cancelled_orders_are_left_alone()
    {
        var productId = (await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 10)).Id;
        var (_, order, payment) = await _factory.OrderAndStartPaymentAsync(productId, 2);
        var (customer, cancelled) = await PlaceOrderAsync(productId, 3);
        await customer.PostAsync($"/api/orders/{cancelled}/cancel", null, Ct);
        await _factory.SimulatePaymentAsync(payment.PaymentId);
        await TestApi.WaitUntilAsync(async () => (await _factory.OrderAsync(order.Id)).Status == OrderStatus.Paid, "paid");

        _factory.Time.Advance(TimeSpan.FromMinutes(16));
        var run = await _factory.RunExpiryAsync();

        Assert.Equal(0, run.OrdersExpired);
        Assert.Equal(8, await _factory.StockOfAsync(productId));
    }

    [Fact]
    public async Task Idempotency_keys_are_deleted_after_their_lifetime()
    {
        var productId = (await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 10)).Id;
        await PlaceOrderAsync(productId, 1);
        _factory.Time.Advance(TimeSpan.FromHours(23));
        await PlaceOrderAsync(productId, 1);
        _factory.Time.Advance(TimeSpan.FromHours(2)); // first key 25 h old, second 2 h

        var run = await _factory.RunExpiryAsync();

        Assert.Equal(1, run.IdempotencyKeysDeleted);
        Assert.Equal(1, await _factory.QueryDbAsync(db => db.IdempotencyKeys.CountAsync(Ct)));
    }

    [Fact]
    public async Task The_background_worker_expires_orders_on_its_own()
    {
        using var factory = new OrderFlowApiFactory(containers, new Dictionary<string, string?>
        {
            ["Checkout:ExpiryWorkerEnabled"] = "true",
            ["Checkout:ExpiryScanSeconds"] = "30",
        });
        var product = await (await factory.NewAdminAsync()).CreateProductAsync(stock: 5);
        var customer = await factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 5);
        var order = await (await customer.CheckoutAsync()).ReadOrderAsync();

        factory.Time.Advance(TimeSpan.FromMinutes(16)); // the worker's timer runs on the same fake clock

        await TestApi.WaitUntilAsync(async () => (await factory.OrderAsync(order.Id)).Status == OrderStatus.Expired, "the worker expired the order");
        Assert.Equal(5, await factory.StockOfAsync(product.Id));
    }

    public void Dispose() => _factory.Dispose();
}
