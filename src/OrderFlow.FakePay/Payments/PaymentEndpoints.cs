using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace OrderFlow.FakePay.Payments;

public sealed record CreatePaymentRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string Reference,
    [property: Range(0.01, 100_000_000)] decimal Amount,
    [property: Required, RegularExpression("^[A-Z]{3}$")] string Currency,
    DateTimeOffset ExpiresAt);

public sealed record PaymentResponse(
    string Id, string Reference, decimal Amount, string Currency, PaymentStatus Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string CheckoutUrl);

public enum SimulatedOutcome
{
    Succeeded,
    Failed,
}

public sealed record SimulateRequest(SimulatedOutcome Outcome);

public static class PaymentEndpoints
{
    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        // Merchant API: needs the secret API key.
        var merchant = app.MapGroup("/v1/payments").WithTags("Merchant API").AddEndpointFilter(RequireApiKey);
        merchant.MapPost("/", Create).WithSummary("Create a payment for a merchant reference (one payment per reference)");
        merchant.MapGet("/{id}", Get).WithSummary("Read a payment");
        merchant.MapPost("/{id}/refund", Refund).WithSummary("Refund a succeeded payment");

        // Customer side: what the hosted payment page does. No API key, as in a real browser.
        app.MapPost("/v1/payments/{id}/simulate", Simulate).WithTags("Hosted page")
            .WithSummary("Act as the customer: pay (Succeeded) or fail to pay (Failed)");
        app.MapGet("/pay/{id}", Page).WithTags("Hosted page").ExcludeFromDescription();
        return app;
    }

    private static async ValueTask<object?> RequireApiKey(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expected = context.HttpContext.RequestServices.GetRequiredService<IOptions<FakePayOptions>>().Value.ApiKey;
        var header = context.HttpContext.Request.Headers.Authorization.ToString();
        var given = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : string.Empty;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected)))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid API key");
        }

        return await next(context);
    }

    private static Results<Created<PaymentResponse>, Ok<PaymentResponse>, ProblemHttpResult> Create(
        CreatePaymentRequest request, PaymentStore store, IOptions<FakePayOptions> options, TimeProvider time)
    {
        var now = time.GetUtcNow();
        if (request.ExpiresAt <= now)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Already expired",
                detail: "expiresAt must be in the future.");
        }

        var candidate = new Payment($"pay_{Guid.CreateVersion7(now):N}", request.Reference, request.Amount, request.Currency,
            PaymentStatus.Pending, now, request.ExpiresAt);
        var (payment, created) = store.GetOrAdd(candidate);
        if (payment.Amount != request.Amount || payment.Currency != request.Currency)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Reference already used",
                detail: $"Reference '{request.Reference}' already has a payment for a different amount.");
        }

        var response = ToResponse(payment, options.Value);
        return created ? TypedResults.Created($"/v1/payments/{payment.Id}", response) : TypedResults.Ok(response);
    }

    private static Results<Ok<PaymentResponse>, NotFound> Get(string id, PaymentStore store, IOptions<FakePayOptions> options) =>
        store.Find(id) is { } payment ? TypedResults.Ok(ToResponse(payment, options.Value)) : TypedResults.NotFound();

    private static Results<Ok<PaymentResponse>, NotFound, ProblemHttpResult> Refund(
        string id, PaymentStore store, WebhookOutbox webhooks, IOptions<FakePayOptions> options, TimeProvider time)
    {
        var (outcome, payment) = store.Refund(id);
        switch (outcome)
        {
            case ChangeOutcome.NotFound:
                return TypedResults.NotFound();
            case ChangeOutcome.WrongStatus:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Not refundable",
                    detail: $"Only a succeeded payment can be refunded; this one is {payment!.Status}.");
            case ChangeOutcome.Changed:
                webhooks.Enqueue(WebhookEvent.For(WebhookEvent.PaymentRefunded, payment!, time.GetUtcNow()));
                break;
        }

        return TypedResults.Ok(ToResponse(payment!, options.Value)); // Changed or Unchanged (already refunded)
    }

    private static Results<Ok<PaymentResponse>, NotFound, ProblemHttpResult> Simulate(
        string id, SimulateRequest request, PaymentStore store, WebhookOutbox webhooks, IOptions<FakePayOptions> options, TimeProvider time)
    {
        var now = time.GetUtcNow();
        var (outcome, payment) = store.Complete(id, request.Outcome == SimulatedOutcome.Succeeded, now);
        switch (outcome)
        {
            case ChangeOutcome.NotFound:
                return TypedResults.NotFound();
            case ChangeOutcome.WrongStatus:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Already completed",
                    detail: $"This payment is already {payment!.Status}.");
            case ChangeOutcome.Expired:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Payment session expired");
        }

        var type = payment!.Status == PaymentStatus.Succeeded ? WebhookEvent.PaymentSucceeded : WebhookEvent.PaymentFailed;
        webhooks.Enqueue(WebhookEvent.For(type, payment, now));
        return TypedResults.Ok(ToResponse(payment, options.Value));
    }

    /// <summary>A bare-bones hosted payment page, so the flow can be tried in a browser.</summary>
    private static IResult Page(string id, PaymentStore store)
    {
        if (store.Find(id) is not { } p)
        {
            return TypedResults.NotFound();
        }

        var amount = WebUtility.HtmlEncode(p.Amount.ToString("N2", CultureInfo.InvariantCulture));
        var html = $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>FakePay checkout</title>
            <style>body{font-family:system-ui,sans-serif;max-width:28rem;margin:3rem auto;padding:0 1rem}button{font-size:1rem;padding:.6rem 1.2rem;margin-right:.5rem}</style></head>
            <body>
              <h1>FakePay</h1>
              <p>Test payment simulator. No real money or card details are involved.</p>
              <p><strong>{{WebUtility.HtmlEncode(p.Currency)}} {{amount}}</strong> &middot; status: <span id="status">{{p.Status}}</span></p>
              <button onclick="send('Succeeded')">Pay</button><button onclick="send('Failed')">Decline</button>
              <script>
                async function send(outcome) {
                  const r = await fetch('/v1/payments/{{WebUtility.UrlEncode(p.Id)}}/simulate', {
                    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ outcome }) });
                  const body = await r.json();
                  document.getElementById('status').textContent = r.ok ? body.status : (body.title || r.status);
                }
              </script>
            </body></html>
            """;
        return TypedResults.Content(html, "text/html");
    }

    private static PaymentResponse ToResponse(Payment p, FakePayOptions options) =>
        new(p.Id, p.Reference, p.Amount, p.Currency, p.Status, p.CreatedAt, p.ExpiresAt, $"{options.PublicBaseUrl.TrimEnd('/')}/pay/{p.Id}");
}
