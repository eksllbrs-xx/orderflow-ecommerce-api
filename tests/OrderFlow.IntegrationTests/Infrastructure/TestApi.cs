using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api.Features.Auth;
using OrderFlow.Api.Features.Cart;
using OrderFlow.Api.Features.Checkout;
using OrderFlow.Api.Features.Orders;
using OrderFlow.Api.Features.Payments;
using OrderFlow.Api.Features.Products;
using OrderFlow.Api.Infrastructure;
using OrderFlow.Domain.Orders;

namespace OrderFlow.IntegrationTests.Infrastructure;

/// <summary>Small helpers so tests read as user stories.</summary>
internal static class TestApi
{
    public const string DefaultPassword = "Correct-Horse-42";

    /// <summary>The API's JSON settings: web defaults plus enums as strings.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task<HttpResponseMessage> RegisterAsync(this HttpClient client, string email, string password = DefaultPassword, string fullName = "Test Customer") =>
        client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(email, password, fullName), Ct);

    public static Task<HttpResponseMessage> LoginAsync(this HttpClient client, string email, string password = DefaultPassword) =>
        client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password), Ct);

    public static HttpClient WithBearer(this HttpClient client, string accessToken)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    public static async Task<HttpClient> NewCustomerAsync(this OrderFlowApiFactory factory)
    {
        var client = factory.CreateClient();
        var email = $"customer-{Guid.NewGuid():N}@example.com";
        (await client.RegisterAsync(email)).EnsureSuccessStatusCode();
        var login = await client.LoginAsync(email);
        login.EnsureSuccessStatusCode();
        return client.WithBearer((await login.Content.ReadFromJsonAsync<AuthResponse>(Ct))!.AccessToken);
    }

    public static async Task<HttpClient> NewAdminAsync(this OrderFlowApiFactory factory)
    {
        var client = factory.CreateClient();
        var login = await client.LoginAsync(OrderFlowApiFactory.AdminEmail, OrderFlowApiFactory.AdminPassword);
        login.EnsureSuccessStatusCode();
        return client.WithBearer((await login.Content.ReadFromJsonAsync<AuthResponse>(Ct))!.AccessToken);
    }

    public static async Task<ProductResponse> CreateProductAsync(
        this HttpClient admin, string? sku = null, string name = "Coffee mug", string category = "Kitchen", decimal price = 349.50m, int stock = 10)
    {
        var response = await admin.PostAsJsonAsync("/api/products",
            new CreateProductRequest(sku ?? $"SKU-{Guid.NewGuid():N}"[..20], name, null, category, price, stock), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ProductResponse>(Json, Ct))!;
    }

    public static async Task<PagedResponse<ProductResponse>> ListProductsAsync(this HttpClient client, string query = "") =>
        (await client.GetFromJsonAsync<PagedResponse<ProductResponse>>($"/api/products{query}", Json, Ct))!;

    public static readonly ShippingAddressDto Address = new("Ana Cruz", "12 Mabini St", "Quezon City", "1100", "+639171234567");

    public static async Task SetCartItemAsync(this HttpClient customer, Guid productId, int quantity) =>
        (await customer.PutAsJsonAsync($"/api/cart/items/{productId}", new SetCartItemRequest(quantity), Ct)).EnsureSuccessStatusCode();

    public static async Task<CartResponse> GetCartAsync(this HttpClient customer) =>
        (await customer.GetFromJsonAsync<CartResponse>("/api/cart", Json, Ct))!;

    /// <summary>POST /api/checkout with a fresh Idempotency-Key unless one is given (pass "" to send none).</summary>
    public static Task<HttpResponseMessage> CheckoutAsync(this HttpClient customer, string? idempotencyKey = null, ShippingAddressDto? shipTo = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/checkout")
        {
            Content = JsonContent.Create(new CheckoutRequest(shipTo ?? Address), options: Json),
        };
        var key = idempotencyKey ?? Guid.NewGuid().ToString();
        if (key.Length > 0)
        {
            request.Headers.Add(IdempotencyGate.HeaderName, key);
        }

        return customer.SendAsync(request, Ct);
    }

    public static async Task<OrderResponse> ReadOrderAsync(this HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        }

        return (await response.Content.ReadFromJsonAsync<OrderResponse>(Json, Ct))!;
    }

    public static async Task<int> StockOfAsync(this OrderFlowApiFactory factory, Guid productId) =>
        await factory.QueryDbAsync(db => db.Products.Where(p => p.Id == productId).Select(p => p.StockOnHand).SingleAsync(Ct));

    public static async Task<PaymentSessionResponse> StartPaymentAsync(this HttpClient customer, Guid orderId)
    {
        var response = await customer.PostAsync($"/api/orders/{orderId}/payment", null, Ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        }

        return (await response.Content.ReadFromJsonAsync<PaymentSessionResponse>(Json, Ct))!;
    }

    /// <summary>Acts as the customer on FakePay's hosted page.</summary>
    public static Task<HttpResponseMessage> SimulatePaymentAsync(this OrderFlowApiFactory factory, string paymentId, string outcome = "Succeeded") =>
        factory.FakePay.CreateClient().PostAsJsonAsync($"/v1/payments/{paymentId}/simulate", new { outcome }, Ct);

    /// <summary>Reads a payment as the merchant would.</summary>
    public static async Task<JsonElement> GetFakePayPaymentAsync(this OrderFlowApiFactory factory, string paymentId)
    {
        var client = factory.FakePay.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FakePayFactory.ApiKey);
        return await client.GetFromJsonAsync<JsonElement>($"/v1/payments/{paymentId}", Ct);
    }

    public static Task<Order> OrderAsync(this OrderFlowApiFactory factory, Guid orderId) =>
        factory.QueryDbAsync(db => db.Orders.AsNoTracking().Include(o => o.History).SingleAsync(o => o.Id == orderId, Ct));

    /// <summary>Polls until <paramref name="condition"/> holds (webhooks arrive asynchronously), failing after a timeout.</summary>
    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            await Task.Delay(25, Ct);
        }
    }

    /// <summary>Checkout of one product as a new customer, then start paying. Returns the customer, order and payment.</summary>
    public static async Task<(HttpClient Customer, OrderResponse Order, PaymentSessionResponse Payment)> OrderAndStartPaymentAsync(
        this OrderFlowApiFactory factory, Guid productId, int quantity = 1)
    {
        var customer = await factory.NewCustomerAsync();
        await customer.SetCartItemAsync(productId, quantity);
        var order = await (await customer.CheckoutAsync()).ReadOrderAsync();
        return (customer, order, await customer.StartPaymentAsync(order.Id));
    }

    /// <summary>One run of the expiry job, as the background worker would do it.</summary>
    public static async Task<ExpiryRun> RunExpiryAsync(this OrderFlowApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OrderExpiry>().RunOnceAsync(Ct);
    }
}
