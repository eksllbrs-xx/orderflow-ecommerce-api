extern alias fakepay;

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace OrderFlow.IntegrationTests.Infrastructure;

/// <summary>
/// Boots the FakePay gateway simulator in memory. Its webhooks go to <paramref name="webhookHandler"/>
/// (normally the in-memory API, through a <see cref="WebhookTap"/>), and it can share the API's fake clock.
/// </summary>
public sealed class FakePayFactory(
    Func<HttpMessageHandler>? webhookHandler = null,
    TimeProvider? time = null,
    IReadOnlyDictionary<string, string?>? settings = null)
    : WebApplicationFactory<fakepay::OrderFlow.FakePay.FakePayEntryPoint>
{
    // Test-only secrets, shared with OrderFlowApiFactory.
    public const string ApiKey = "test-fakepay-api-key-0123456789";
    public const string WebhookSecret = "test-fakepay-webhook-secret-0123456789";
    public const string BaseUrl = "http://fakepay.test";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        var defaults = new Dictionary<string, string?>
        {
            ["FakePay:ApiKey"] = ApiKey,
            ["FakePay:WebhookSecret"] = WebhookSecret,
            ["FakePay:WebhookUrl"] = "http://api.test/api/payments/webhook",
            ["FakePay:PublicBaseUrl"] = BaseUrl,
            ["FakePay:RetryDelaysSeconds"] = string.Join(',', Enumerable.Repeat("0.05", 60)), // retry fast, for ~3 s
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            defaults[key] = value;
        }

        foreach (var (key, value) in defaults)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
        {
            if (time is not null)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(time);
            }

            if (webhookHandler is not null)
            {
                services.AddHttpClient("webhooks")
                    .ConfigurePrimaryHttpMessageHandler(webhookHandler)
                    .SetHandlerLifetime(Timeout.InfiniteTimeSpan); // keep the one tap for the whole test
            }
        });
    }
}

/// <summary>
/// Sits between FakePay and the API: counts webhook deliveries, records them, and can make them
/// fail (as if the shop were down) to exercise FakePay's retries.
/// </summary>
public sealed class WebhookTap(Func<HttpMessageHandler> createInner) : HttpMessageHandler
{
    private readonly Lazy<HttpMessageInvoker> _inner = new(() => new HttpMessageInvoker(createInner()));
    private int _attempts;
    private int _failuresToInject;
    private volatile bool _held;

    /// <summary>Delivery attempts that reached the tap, including failed ones.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    /// <summary>Responses the API gave, in order.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<(System.Net.HttpStatusCode Status, string Body)> Responses { get; } = new();

    /// <summary>Answer the next <paramref name="count"/> deliveries with 503 without passing them on.</summary>
    public void FailNext(int count) => Volatile.Write(ref _failuresToInject, count);

    /// <summary>Answer every delivery with 503 until <see cref="Release"/>.</summary>
    public void Hold() => _held = true;

    public void Release() => _held = false;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attempts);
        if (_held || Interlocked.Decrement(ref _failuresToInject) >= 0)
        {
            return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        }

        var response = await _inner.Value.SendAsync(request, cancellationToken);
        Responses.Enqueue((response.StatusCode, await response.Content.ReadAsStringAsync(cancellationToken)));
        return response;
    }
}
