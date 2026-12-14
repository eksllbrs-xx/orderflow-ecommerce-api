using System.Net.Http.Json;
using System.Text.Json;

namespace OrderFlow.Api.Infrastructure.Payments;

/// <summary>A payment session at the gateway: where to send the customer to pay.</summary>
public sealed record PaymentSession(string PaymentId, string CheckoutUrl);

/// <summary>The gateway could not be reached or refused the request.</summary>
public sealed class PaymentGatewayException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The shop's view of a payment provider (ADR-001). <see cref="FakePayGateway"/> talks to the bundled
/// simulator; a real provider would be one more implementation of this interface.
/// </summary>
public interface IPaymentGateway
{
    /// <summary>Creates (or, for a reference seen before, returns) the payment for an order.</summary>
    Task<PaymentSession> CreatePaymentAsync(Guid orderId, decimal amount, string currency, DateTime expiresUtc, CancellationToken ct);

    /// <summary>Refunds a payment. Refunding one that is already refunded succeeds.</summary>
    Task RefundAsync(string paymentId, CancellationToken ct);
}

public sealed class FakePayGateway(HttpClient http) : IPaymentGateway
{
    public const string HttpClientName = "fakepay";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record CreatePayment(string Reference, decimal Amount, string Currency, DateTimeOffset ExpiresAt);

    private sealed record PaymentDto(string Id, string CheckoutUrl);

    public async Task<PaymentSession> CreatePaymentAsync(Guid orderId, decimal amount, string currency, DateTime expiresUtc, CancellationToken ct)
    {
        // The order id is the reference: FakePay keeps one payment per reference, so retrying is safe.
        var body = new CreatePayment(orderId.ToString(), amount, currency, new DateTimeOffset(expiresUtc, TimeSpan.Zero));
        var payment = await SendAsync<PaymentDto>(HttpMethod.Post, "v1/payments", JsonContent.Create(body, options: Json), ct);
        return new PaymentSession(payment.Id, payment.CheckoutUrl);
    }

    public async Task RefundAsync(string paymentId, CancellationToken ct) =>
        await SendAsync<PaymentDto>(HttpMethod.Post, $"v1/payments/{Uri.EscapeDataString(paymentId)}/refund", null, ct);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(ct);
                throw new PaymentGatewayException($"{method} {path} returned {(int)response.StatusCode}: {detail}");
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new PaymentGatewayException($"{method} {path} returned an empty body.");
        }
        catch (HttpRequestException ex)
        {
            throw new PaymentGatewayException($"{method} {path} failed: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PaymentGatewayException($"{method} {path} timed out.", ex);
        }
    }
}
