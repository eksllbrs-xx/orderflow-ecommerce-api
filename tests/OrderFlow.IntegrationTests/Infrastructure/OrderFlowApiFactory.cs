using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using OrderFlow.Api.Data;
using OrderFlow.Api.Infrastructure.Payments;

namespace OrderFlow.IntegrationTests.Infrastructure;

/// <summary>
/// Boots the real OrderFlow.Api in memory against its own fresh MySQL database and the shared Redis,
/// with a controllable clock, test-only secrets and a counter of SQL queries against the products table.
/// </summary>
public sealed class OrderFlowApiFactory : WebApplicationFactory<Program>
{
    public const string AdminEmail = "admin@orderflow.test";
    public const string AdminPassword = "Admin-Password-123";

    // Test-only key; real keys come from secrets / environment variables.
    public const string TestSigningKey = "integration-tests-signing-key-0123456789-abcdef";

    private readonly Dictionary<string, string?> _settings;

    public OrderFlowApiFactory(
        ContainersFixture containers,
        IReadOnlyDictionary<string, string?>? settings = null,
        IReadOnlyDictionary<string, string?>? fakePaySettings = null)
    {
        // Defaults first; anything the test passes in wins.
        _settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:OrderFlowDb"] = containers.NewDatabaseConnectionString(),
            ["ConnectionStrings:Redis"] = containers.RedisConnectionString,
            ["Database:MigrateOnStartup"] = "true",
            ["Cache:InstanceName"] = $"test-{Guid.NewGuid():N}:", // test apps never see each other's cache entries
            ["Jwt:SigningKey"] = TestSigningKey,
            ["SeedAdmin:Email"] = AdminEmail,
            ["SeedAdmin:Password"] = AdminPassword,
            ["Auth:RateLimitPermitLimit"] = "10000",
            ["Payments:BaseUrl"] = FakePayFactory.BaseUrl,
            ["Payments:ApiKey"] = FakePayFactory.ApiKey,
            ["Payments:WebhookSecret"] = FakePayFactory.WebhookSecret,
            ["Checkout:ExpiryWorkerEnabled"] = "false", // tests run expiry explicitly via OrderExpiry
        };

        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            _settings[key] = value;
        }

        // FakePay runs in memory too, on the same fake clock; its webhooks reach this API through the tap.
        Webhooks = new WebhookTap(() => Server.CreateHandler());
        FakePay = new FakePayFactory(() => Webhooks, Time, fakePaySettings);
    }

    /// <summary>The gateway simulator this API talks to.</summary>
    public FakePayFactory FakePay { get; }

    /// <summary>Webhook deliveries from FakePay to this API.</summary>
    public WebhookTap Webhooks { get; }

    /// <summary>Settings this app runs with, e.g. to start a second instance on the same database and cache.</summary>
    public IReadOnlyDictionary<string, string?> Settings => _settings;

    /// <summary>
    /// Starts at the real current time; tests move it forward to simulate expiry. Each read advances
    /// it by 1 ms, as a real clock would: HybridCache treats an entry stamped at the very instant of
    /// a tag invalidation as invalidated, so a fully frozen clock would make every entry stale.
    /// </summary>
    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow) { AutoAdvanceAmount = TimeSpan.FromMilliseconds(1) };

    /// <summary>Counts SELECTs that read the products table, to observe cache hits and misses.</summary>
    public SqlCounter ProductQueries { get; } = new("`products`");

    /// <summary>Runs a query against this test's database.</summary>
    public async Task<T> QueryDbAsync<T>(Func<OrderFlowDbContext, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<OrderFlowDbContext>());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Time);
            services.ConfigureDbContext<OrderFlowDbContext>(o => o.AddInterceptors(ProductQueries));
            services.AddHttpClient(FakePayGateway.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => FakePay.Server.CreateHandler());
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            FakePay.Dispose();
            Webhooks.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await FakePay.DisposeAsync();
        Webhooks.Dispose();
        await base.DisposeAsync();
    }
}
