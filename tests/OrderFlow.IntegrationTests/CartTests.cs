using System.Net;
using System.Net.Http.Json;
using OrderFlow.Api.Features.Cart;
using OrderFlow.Api.Features.Products;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

public sealed class CartTests(ContainersFixture containers) : IDisposable
{
    private readonly OrderFlowApiFactory _factory = new(containers);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Customers_add_change_and_remove_cart_items()
    {
        var admin = await _factory.NewAdminAsync();
        var mug = await admin.CreateProductAsync(name: "Mug", price: 300m);
        var plate = await admin.CreateProductAsync(name: "Plate", price: 120.50m);
        var customer = await _factory.NewCustomerAsync();

        await customer.SetCartItemAsync(mug.Id, 2);
        await customer.SetCartItemAsync(plate.Id, 1);
        await customer.SetCartItemAsync(mug.Id, 3); // change, not add
        var full = await customer.GetCartAsync();
        await customer.DeleteAsync($"/api/cart/items/{plate.Id}", Ct);
        var afterRemove = await customer.GetCartAsync();

        Assert.Equal([("Mug", 3), ("Plate", 1)], full.Items.Select(i => (i.Name, i.Quantity)));
        Assert.Equal((300m * 3) + 120.50m, full.Subtotal);
        Assert.True(full.CanCheckOut);
        Assert.Equal(["Mug"], afterRemove.Items.Select(i => i.Name));
    }

    [Fact]
    public async Task Invalid_quantities_and_unknown_or_inactive_products_are_rejected()
    {
        var admin = await _factory.NewAdminAsync();
        var product = await admin.CreateProductAsync();
        (await admin.PutAsJsonAsync($"/api/products/{product.Id}", new UpdateProductRequest("Gone", null, "Kitchen", 10m, IsActive: false), Ct))
            .EnsureSuccessStatusCode();
        var active = await admin.CreateProductAsync();
        var customer = await _factory.NewCustomerAsync();

        var tooMany = await customer.PutAsJsonAsync($"/api/cart/items/{active.Id}", new SetCartItemRequest(100), Ct);
        var zero = await customer.PutAsJsonAsync($"/api/cart/items/{active.Id}", new SetCartItemRequest(0), Ct);
        var inactive = await customer.PutAsJsonAsync($"/api/cart/items/{product.Id}", new SetCartItemRequest(1), Ct);
        var unknown = await customer.PutAsJsonAsync($"/api/cart/items/{Guid.NewGuid()}", new SetCartItemRequest(1), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, inactive.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task The_cart_flags_items_that_can_no_longer_be_bought()
    {
        var admin = await _factory.NewAdminAsync();
        var product = await admin.CreateProductAsync(stock: 5);
        var customer = await _factory.NewCustomerAsync();
        await customer.SetCartItemAsync(product.Id, 4);

        (await admin.PostAsJsonAsync($"/api/products/{product.Id}/stock-adjustments", new StockAdjustmentRequest(-2, null), Ct))
            .EnsureSuccessStatusCode();
        var cart = await customer.GetCartAsync();

        Assert.False(cart.Items.Single().Available);
        Assert.False(cart.CanCheckOut);
    }

    [Fact]
    public async Task Carts_are_private_and_for_customers_only()
    {
        var product = await (await _factory.NewAdminAsync()).CreateProductAsync();
        var first = await _factory.NewCustomerAsync();
        var second = await _factory.NewCustomerAsync();
        await first.SetCartItemAsync(product.Id, 1);

        var asAdmin = await (await _factory.NewAdminAsync()).GetAsync("/api/cart", Ct);
        var anonymous = await _factory.CreateClient().GetAsync("/api/cart", Ct);

        Assert.Empty((await second.GetCartAsync()).Items);
        Assert.Equal(HttpStatusCode.Forbidden, asAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    public void Dispose() => _factory.Dispose();
}
