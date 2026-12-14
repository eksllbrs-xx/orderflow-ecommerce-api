using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderFlow.Api.Features.Checkout;
using OrderFlow.Api.Features.Products;
using OrderFlow.Domain.Orders;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class CheckoutTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<int> OrderCountAsync() => _factory.QueryDbAsync(db => db.Orders.CountAsync(Ct));

    // ---------- placing an order ----------

    [Fact]
    public async Task Checkout_creates_an_order_reserves_stock_and_empties_the_cart()
    {
        var admin = await _factory.NewAdminAsync();
        var mug = await admin.CreateProductAsync(sku: "MUG-1", name: "Mug", price: 300m, stock: 10);
        var plate = await admin.CreateProductAsync(sku: "PLATE-1", name: "Plate", price: 120.50m, stock: 5);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(mug.Id, 2);
        await customer.SetCartItemAsync(plate.Id, 5);

        var response = await customer.CheckoutAsync();
        var order = await response.ReadOrderAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/api/orders/{order.Id}", response.Headers.Location?.OriginalString);
        Assert.Equal(OrderStatus.PendingPayment, order.Status);
        Assert.Equal((300m * 2) + (120.50m * 5), order.Total);
        Assert.Equal(["MUG-1", "PLATE-1"], order.Lines.Select(l => l.Sku));
        Assert.Equal("Quezon City", order.ShipTo.City);
        Assert.Equal(8, await _factory.StockOfAsync(mug.Id));
        Assert.Equal(0, await _factory.StockOfAsync(plate.Id));
        Assert.Empty((await customer.GetCartAsync()).Items);
    }

    [Fact]
    public async Task Orders_keep_the_price_paid_at_checkout()
    {
        var admin = await _factory.NewAdminAsync();
        var mug = await admin.CreateProductAsync(name: "Mug", price: 300m);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(mug.Id, 1);
        var order = await (await customer.CheckoutAsync()).ReadOrderAsync();

        (await admin.PutAsJsonAsync($"/api/products/{mug.Id}", new UpdateProductRequest("Mug v2", null, "Kitchen", 999m, true), Ct))
            .EnsureSuccessStatusCode();
        var reread = await customer.GetFromJsonAsync<Api.Features.Orders.OrderResponse>($"/api/orders/{order.Id}", TestApi.Json, Ct);

        Assert.Equal(300m, reread!.Total);
        Assert.Equal("Mug", reread.Lines.Single().Name);
    }

    [Fact]
    public async Task An_empty_cart_cannot_be_checked_out()
    {
        var response = await (await _factory.NewCustomerAsync()).CheckoutAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("cart", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task If_any_line_is_short_nothing_is_reserved()
    {
        var admin = await _factory.NewAdminAsync();
        var plenty = await admin.CreateProductAsync(sku: "PLENTY-1", stock: 50);
        var scarce = await admin.CreateProductAsync(sku: "SCARCE-1", stock: 3);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(plenty.Id, 10);
        await customer.SetCartItemAsync(scarce.Id, 3);
        (await admin.PostAsJsonAsync($"/api/products/{scarce.Id}/stock-adjustments", new StockAdjustmentRequest(-1, "Damaged"), Ct))
            .EnsureSuccessStatusCode(); // 2 left, 3 in the cart

        var response = await customer.CheckoutAsync();
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("[\"SCARCE-1\"]", problem!.Extensions["unavailableSkus"]!.ToString());
        Assert.Equal(50, await _factory.StockOfAsync(plenty.Id)); // the other line was rolled back
        Assert.Equal(2, await _factory.StockOfAsync(scarce.Id));
        Assert.Equal(2, (await customer.GetCartAsync()).Items.Count); // cart kept so the customer can fix it
        Assert.Equal(0, await OrderCountAsync());
    }

    [Fact]
    public async Task Ten_buyers_racing_for_three_items_produce_exactly_three_orders()
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 3);
        var customers = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            var c = await _factory.NewCustomerAsync();
            await c.SetCartItemAsync(product.Id, 1);
            return c;
        }));

        var responses = await Task.WhenAll(customers.Select(c => c.CheckoutAsync()));

        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(7, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(0, await _factory.StockOfAsync(product.Id));
        Assert.Equal(3, await OrderCountAsync());
    }

    [Fact]
    public async Task Orders_locking_the_same_products_in_opposite_cart_order_do_not_deadlock()
    {
        var admin = await _factory.NewAdminAsync();
        var a = await admin.CreateProductAsync(stock: 1000);
        var b = await admin.CreateProductAsync(stock: 1000);
        var customers = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            var c = await _factory.NewCustomerAsync();
            var (first, second) = i % 2 == 0 ? (a, b) : (b, a); // half add A then B, half B then A
            await c.SetCartItemAsync(first.Id, 1);
            await c.SetCartItemAsync(second.Id, 1);
            return c;
        }));

        var responses = await Task.WhenAll(customers.Select(c => c.CheckoutAsync()));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(980, await _factory.StockOfAsync(a.Id));
        Assert.Equal(980, await _factory.StockOfAsync(b.Id));
    }

    // ---------- idempotency (ADR-003) ----------

    [Fact]
    public async Task Repeating_a_checkout_with_the_same_key_returns_the_same_order_once()
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 10);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 2);
        var key = Guid.NewGuid().ToString();

        var first = await customer.CheckoutAsync(key);
        var retry = await customer.CheckoutAsync(key);
        var firstBody = await first.Content.ReadAsStringAsync(Ct);
        var retryBody = await retry.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(firstBody, retryBody);
        Assert.Equal(first.Headers.Location, retry.Headers.Location);
        Assert.False(first.Headers.Contains(IdempotencyGate.ReplayedHeader));
        Assert.Equal("true", retry.Headers.GetValues(IdempotencyGate.ReplayedHeader).Single());
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(8, await _factory.StockOfAsync(product.Id)); // reserved once
    }

    [Fact]
    public async Task Ten_simultaneous_requests_with_one_key_create_one_order()
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 100);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 1);
        var key = Guid.NewGuid().ToString();

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => customer.CheckoutAsync(key)));

        // Each is either the original 201, a replay of it, or "still in progress" (409, retry later).
        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }));
        var orderIds = new HashSet<Guid>();
        foreach (var created in responses.Where(r => r.StatusCode == HttpStatusCode.Created))
        {
            orderIds.Add((await created.ReadOrderAsync()).Id);
        }

        Assert.Single(orderIds);
        Assert.Equal(1, await OrderCountAsync());
        Assert.Equal(99, await _factory.StockOfAsync(product.Id));
    }

    [Fact]
    public async Task Reusing_a_key_for_a_different_request_returns_422()
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync();
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 1);
        var key = Guid.NewGuid().ToString();
        await customer.CheckoutAsync(key);

        var otherAddress = await customer.CheckoutAsync(key, TestApi.Address with { City = "Makati" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, otherAddress.StatusCode);
    }

    [Fact]
    public async Task A_missing_key_is_rejected()
    {
        var response = await (await _factory.NewCustomerAsync()).CheckoutAsync(idempotencyKey: "");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(IdempotencyGate.HeaderName, await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_failed_checkout_the_same_key_can_be_used_again()
    {
        var admin = await _factory.NewAdminAsync();
        var product = await admin.CreateProductAsync(stock: 1);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 2); // more than in stock
        var key = Guid.NewGuid().ToString();

        var failed = await customer.CheckoutAsync(key);
        await customer.SetCartItemAsync(product.Id, 1);
        var retried = await customer.CheckoutAsync(key);

        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
    }

    [Fact]
    public async Task Keys_belong_to_one_customer()
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync(stock: 10);
        var first = await _factory.NewCustomerAsync();
        var second = await _factory.NewCustomerAsync();
        await first.SetCartItemAsync(product.Id, 1);
        await second.SetCartItemAsync(product.Id, 1);
        const string SharedKey = "order-1"; // two apps that both start counting at 1

        var a = await (await first.CheckoutAsync(SharedKey)).ReadOrderAsync();
        var b = await (await second.CheckoutAsync(SharedKey)).ReadOrderAsync();

        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.CustomerId, b.CustomerId);
    }

    public void Dispose() => _factory.Dispose();
}
