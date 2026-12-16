using System.Net;
using System.Net.Http.Json;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Api.Infrastructure;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class OrderTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(HttpClient Customer, OrderResponse Order, Guid ProductId)> PlaceOrderAsync(int stock = 10, int quantity = 2)
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync(stock: stock);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, quantity);
        return (customer, await (await customer.CheckoutAsync()).ReadOrderAsync(), product.Id);
    }

    [Fact]
    public async Task Customers_see_only_their_own_orders_and_admins_see_all()
    {
        var (first, order, _) = await PlaceOrderAsync();
        var (second, _, _) = await PlaceOrderAsync();
        var admin = await _factory.NewAdminAsync();

        var firstList = await first.GetFromJsonAsync<PagedResponse<OrderResponse>>("/api/orders", TestApi.Json, Ct);
        var adminList = await admin.GetFromJsonAsync<PagedResponse<OrderResponse>>("/api/orders?status=PendingPayment", TestApi.Json, Ct);
        var otherCustomersOrder = await second.GetAsync($"/api/orders/{order.Id}", Ct);

        Assert.Equal([order.Id], firstList!.Items.Select(o => o.Id));
        Assert.Equal(2, adminList!.TotalCount);
        Assert.Equal(HttpStatusCode.NotFound, otherCustomersOrder.StatusCode);
    }

    [Fact]
    public async Task Cancelling_an_unpaid_order_returns_its_stock_and_is_recorded()
    {
        var (customer, order, productId) = await PlaceOrderAsync(stock: 10, quantity: 4);
        Assert.Equal(6, await _factory.StockOfAsync(productId));

        var cancel = await customer.PostAsync($"/api/orders/{order.Id}/cancel", null, Ct);
        var history = await customer.GetFromJsonAsync<List<OrderHistoryEntry>>($"/api/orders/{order.Id}/history", TestApi.Json, Ct);

        Assert.Equal(OrderStatus.Cancelled, (await cancel.ReadOrderAsync()).Status);
        Assert.Equal(10, await _factory.StockOfAsync(productId));
        Assert.Equal([(null, OrderStatus.PendingPayment), (OrderStatus.PendingPayment, OrderStatus.Cancelled)],
            history!.Select(h => (h.From, h.To)));
        Assert.StartsWith("customer:", history![1].Actor, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_order_cannot_be_cancelled_twice_or_by_another_customer()
    {
        var (customer, order, productId) = await PlaceOrderAsync(stock: 10, quantity: 4);
        var stranger = await _factory.NewCustomerAsync();

        var byStranger = await stranger.PostAsync($"/api/orders/{order.Id}/cancel", null, Ct);
        await customer.PostAsync($"/api/orders/{order.Id}/cancel", null, Ct);
        var again = await customer.PostAsync($"/api/orders/{order.Id}/cancel", null, Ct);

        Assert.Equal(HttpStatusCode.NotFound, byStranger.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Equal(10, await _factory.StockOfAsync(productId)); // returned once, not twice
    }

    [Fact]
    public async Task Simultaneous_cancels_return_the_stock_exactly_once()
    {
        var (customer, order, productId) = await PlaceOrderAsync(stock: 10, quantity: 4);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => customer.PostAsync($"/api/orders/{order.Id}/cancel", null, Ct)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK),
            r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Conflict, HttpStatusCode.BadRequest })); // never a 500
        Assert.Equal(10, await _factory.StockOfAsync(productId));
    }

    public void Dispose() => _factory.Dispose();
}
