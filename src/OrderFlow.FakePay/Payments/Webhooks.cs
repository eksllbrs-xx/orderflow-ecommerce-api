using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace OrderFlow.FakePay.Payments;

public sealed record WebhookEventData(string PaymentId, string Reference, decimal Amount, string Currency);

/// <summary>A payment result sent to the merchant. <see cref="Id"/> is the same on every delivery of the event.</summary>
public sealed record WebhookEvent(string Id, string Type, DateTimeOffset CreatedAt, WebhookEventData Data)
{
    public const string PaymentSucceeded = "payment.succeeded";
    public const string PaymentFailed = "payment.failed";
    public const string PaymentRefunded = "payment.refunded";

    public static WebhookEvent For(string type, Payment p, DateTimeOffset now) =>
        new($"evt_{Guid.CreateVersion7(now):N}", type, now, new WebhookEventData(p.Id, p.Reference, p.Amount, p.Currency));
}

/// <summary>Signs webhook bodies the way Stripe does: <c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body"&gt;</c>.</summary>
public static class WebhookSigner
{
    public const string HeaderName = "FakePay-Signature";

    public static string Sign(string secret, long unixSeconds, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{unixSeconds}.{body}"));
        return $"t={unixSeconds},v1={Convert.ToHexStringLower(mac)}";
    }
}

/// <summary>Events waiting to be delivered.</summary>
public sealed class WebhookOutbox
{
    private readonly Channel<WebhookEvent> _channel = Channel.CreateUnbounded<WebhookEvent>();

    public ChannelReader<WebhookEvent> Reader => _channel.Reader;

    public void Enqueue(WebhookEvent webhookEvent) => _channel.Writer.TryWrite(webhookEvent);
}

/// <summary>
/// Delivers webhooks: each event is signed afresh on every attempt and retried on the configured
/// schedule until the merchant answers 2xx. With <c>DuplicateDeliveries</c> on, a delivered event is sent once more.
/// </summary>
public sealed partial class WebhookDispatcher(
    WebhookOutbox queue, IHttpClientFactory httpClients, IOptions<FakePayOptions> options, TimeProvider time, ILogger<WebhookDispatcher> logger)
    : BackgroundService
{
    public const string HttpClientName = "webhooks";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var webhookEvent in queue.Reader.ReadAllAsync(stoppingToken))
        {
            // Deliveries run independently, so one slow merchant response doesn't hold up the others.
            _ = DeliverAsync(webhookEvent, stoppingToken);
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed delivery must never stop the dispatcher.")]
    private async Task DeliverAsync(WebhookEvent webhookEvent, CancellationToken ct)
    {
        try
        {
            var body = JsonSerializer.Serialize(webhookEvent, Json);
            var copies = options.Value.DuplicateDeliveries ? 2 : 1;
            for (var copy = 1; copy <= copies; copy++)
            {
                if (!await DeliverWithRetriesAsync(webhookEvent, body, ct))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            LogDeliveryCrashed(ex, webhookEvent.Id);
        }
    }

    private async Task<bool> DeliverWithRetriesAsync(WebhookEvent webhookEvent, string body, CancellationToken ct)
    {
        var settings = options.Value;
        var delays = settings.RetryDelays();
        var http = httpClients.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, settings.WebhookUrl)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.Add(WebhookSigner.HeaderName, WebhookSigner.Sign(settings.WebhookSecret, time.GetUtcNow().ToUnixTimeSeconds(), body));

            string failure;
            try
            {
                using var response = await http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    LogDelivered(webhookEvent.Id, webhookEvent.Type, attempt);
                    return true;
                }

                failure = $"HTTP {(int)response.StatusCode}";
            }
            catch (HttpRequestException ex)
            {
                failure = ex.Message;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                failure = "timeout";
            }

            if (attempt > delays.Count)
            {
                LogGaveUp(webhookEvent.Id, attempt, failure);
                return false;
            }

            LogRetrying(webhookEvent.Id, attempt, failure, delays[attempt - 1]);
            await Task.Delay(delays[attempt - 1], ct);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookEventId} ({Type}) delivered on attempt {Attempt}")]
    private partial void LogDelivered(string webhookEventId, string type, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookEventId} attempt {Attempt} failed ({Failure}); retrying in {Delay}")]
    private partial void LogRetrying(string webhookEventId, int attempt, string failure, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook {WebhookEventId} gave up after {Attempts} attempts ({Failure})")]
    private partial void LogGaveUp(string webhookEventId, int attempts, string failure);

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook {WebhookEventId} delivery crashed")]
    private partial void LogDeliveryCrashed(Exception exception, string webhookEventId);
}
