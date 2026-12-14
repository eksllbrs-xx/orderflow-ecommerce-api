extern alias fakepay;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OrderFlow.Api.Infrastructure.Payments;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

/// <summary>The gateway simulator on its own, with a fake merchant that records webhooks.</summary>
public sealed class FakePayTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ConcurrentQueue<(string? Signature, string Body)> _received = new();
    private readonly FakePayFactory _fakePay;

    public FakePayTests() => _fakePay = new FakePayFactory(() => new RecordingMerchant(_received), _time);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient Merchant(string apiKey = FakePayFactory.ApiKey)
    {
        var client = _fakePay.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private Task<HttpResponseMessage> CreateAsync(string reference, decimal amount = 250m, HttpClient? client = null) =>
        (client ?? Merchant()).PostAsJsonAsync("/v1/payments", new { reference, amount, currency = "PHP", expiresAt = _time.GetUtcNow().AddMinutes(15) }, Ct);

    private static async Task<string> IdOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;

    [Fact]
    public async Task The_merchant_api_needs_the_api_key()
    {
        var response = await CreateAsync("order-1", client: Merchant("not-the-key-0123456789"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task One_reference_gets_one_payment()
    {
        var first = await CreateAsync("order-1");
        var again = await CreateAsync("order-1");
        var otherAmount = await CreateAsync("order-1", amount: 999m);

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict), (first.StatusCode, again.StatusCode, otherAmount.StatusCode));
        Assert.Equal(await IdOf(first), await IdOf(again));
    }

    [Fact]
    public async Task A_payment_sends_one_signed_webhook_that_the_shop_can_verify()
    {
        var id = await IdOf(await CreateAsync("order-1"));

        await _fakePay.CreateClient().PostAsJsonAsync($"/v1/payments/{id}/simulate", new { outcome = "Succeeded" }, Ct);
        await TestApi.WaitUntilAsync(() => Task.FromResult(!_received.IsEmpty), "a webhook arrived");

        var (signature, body) = Assert.Single(_received);
        Assert.True(WebhookSignature.IsValid(FakePayFactory.WebhookSecret, signature, body, _time.GetUtcNow(), TimeSpan.FromMinutes(5)));
        var evt = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal("payment.succeeded", evt.GetProperty("type").GetString());
        Assert.Equal(("order-1", 250m), (evt.GetProperty("data").GetProperty("reference").GetString(), evt.GetProperty("data").GetProperty("amount").GetDecimal()));
    }

    [Fact]
    public async Task A_payment_completes_once_and_not_after_it_expired()
    {
        var paid = await IdOf(await CreateAsync("order-1"));
        var late = await IdOf(await CreateAsync("order-2"));
        var payer = _fakePay.CreateClient();

        var first = await payer.PostAsJsonAsync($"/v1/payments/{paid}/simulate", new { outcome = "Succeeded" }, Ct);
        var second = await payer.PostAsJsonAsync($"/v1/payments/{paid}/simulate", new { outcome = "Failed" }, Ct);
        _time.Advance(TimeSpan.FromMinutes(16));
        var expired = await payer.PostAsJsonAsync($"/v1/payments/{late}/simulate", new { outcome = "Succeeded" }, Ct);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.Conflict), (first.StatusCode, second.StatusCode, expired.StatusCode));
    }

    [Fact]
    public async Task Only_a_succeeded_payment_can_be_refunded_and_refunding_twice_is_harmless()
    {
        var id = await IdOf(await CreateAsync("order-1"));
        var merchant = Merchant();

        var beforePaying = await merchant.PostAsync($"/v1/payments/{id}/refund", null, Ct);
        await _fakePay.CreateClient().PostAsJsonAsync($"/v1/payments/{id}/simulate", new { outcome = "Succeeded" }, Ct);
        var refund = await merchant.PostAsync($"/v1/payments/{id}/refund", null, Ct);
        var again = await merchant.PostAsync($"/v1/payments/{id}/refund", null, Ct);

        Assert.Equal((HttpStatusCode.Conflict, HttpStatusCode.OK, HttpStatusCode.OK), (beforePaying.StatusCode, refund.StatusCode, again.StatusCode));
        Assert.Equal("Refunded", (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_hosted_payment_page_shows_the_amount()
    {
        var id = await IdOf(await CreateAsync("order-1", amount: 1234.5m));

        var page = await _fakePay.CreateClient().GetStringAsync($"/pay/{id}", Ct);

        Assert.Contains("PHP 1,234.50", page, StringComparison.Ordinal);
    }

    public void Dispose() => _fakePay.Dispose();

    /// <summary>A merchant endpoint that accepts every webhook and records it.</summary>
    private sealed class RecordingMerchant(ConcurrentQueue<(string? Signature, string Body)> received) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var signature = request.Headers.TryGetValues("FakePay-Signature", out var values) ? values.Single() : null;
            received.Enqueue((signature, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
