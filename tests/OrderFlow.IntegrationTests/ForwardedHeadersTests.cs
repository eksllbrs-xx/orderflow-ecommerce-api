using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OrderFlow.Api.Features.Auth;
using OrderFlow.IntegrationTests.Infrastructure;

namespace OrderFlow.IntegrationTests;

/// <summary>
/// The sign-in rate limit behind a reverse proxy (ADR-011). Each request says which address its connection
/// comes from, as a real connection would.
/// </summary>
public sealed class ForwardedHeadersTests(ContainersFixture containers)
{
    private const string Proxy = "10.0.0.2";
    private const string SomeoneElse = "10.0.0.9";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestApp Api(bool trustProxy)
    {
        var settings = new Dictionary<string, string?> { ["Auth:RateLimitPermitLimit"] = "3" };
        if (trustProxy)
        {
            settings["ForwardedHeaders:TrustedProxies:0"] = Proxy;
        }

        // The in-memory test server has no real connections, so a filter that runs before the app's own
        // middleware sets the connection's address from a test-only header.
        var factory = new OrderFlowApiFactory(containers, settings);
        return new TestApp(factory, factory.WithWebHostBuilder(host =>
            host.ConfigureServices(services => services.AddSingleton<IStartupFilter, TestConnectionAddress>())));
    }

    /// <summary>The app with the test filter, and the factory it was made from, disposed together.</summary>
    private sealed record TestApp(OrderFlowApiFactory Factory, WebApplicationFactory<Program> App) : IDisposable
    {
        public void Dispose()
        {
            App.Dispose();
            Factory.Dispose();
        }
    }

    /// <summary>A failed sign-in from <paramref name="from"/>, with an optional X-Forwarded-For header.</summary>
    private static async Task<int> LoginAsync(TestApp api, string from, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest("someone@example.com", "Wrong-Password-1")),
        };
        request.Headers.Add(TestConnectionAddress.Header, from);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        using var response = await api.App.CreateClient().SendAsync(request, Ct);
        return (int)response.StatusCode;
    }

    private sealed class TestConnectionAddress : IStartupFilter
    {
        public const string Header = "X-Test-Connection-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, nextMiddleware) =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Parse(http.Request.Headers[Header].ToString());
                return nextMiddleware(http);
            });
            next(app);
        };
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_each_client_has_its_own_limit()
    {
        using var api = Api(trustProxy: true);

        var ana = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            ana.Add(await LoginAsync(api, Proxy, forwardedFor: "203.0.113.7"));
        }

        var ben = await LoginAsync(api, Proxy, forwardedFor: "198.51.100.4");

        Assert.Equal([401, 401, 401, 429], ana);
        Assert.Equal(401, ben); // a different client behind the same proxy is not locked out by Ana's attempts
    }

    [Fact]
    public async Task A_client_cannot_dodge_the_limit_by_writing_its_own_forwarded_header_through_the_proxy()
    {
        using var api = Api(trustProxy: true);

        // The client sends a made-up address each time; the proxy appends the address it really saw.
        var statuses = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add(await LoginAsync(api, Proxy, forwardedFor: $"192.0.2.{i + 1}, 203.0.113.7"));
        }

        Assert.Equal([401, 401, 401, 429], statuses);
    }

    [Fact]
    public async Task The_header_is_ignored_from_an_address_that_is_not_a_trusted_proxy()
    {
        using var api = Api(trustProxy: true);

        var statuses = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add(await LoginAsync(api, SomeoneElse, forwardedFor: $"192.0.2.{i + 1}"));
        }

        Assert.Equal([401, 401, 401, 429], statuses);
    }

    [Fact]
    public async Task Without_trusted_proxies_the_header_is_ignored()
    {
        using var api = Api(trustProxy: false);

        var statuses = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            statuses.Add(await LoginAsync(api, Proxy, forwardedFor: $"192.0.2.{i + 1}"));
        }

        Assert.Equal([401, 401, 401, 429], statuses);
    }

    [Fact]
    public void A_trusted_proxy_that_is_not_an_IP_address_stops_the_app_from_starting()
    {
        using var api = new OrderFlowApiFactory(containers, new Dictionary<string, string?>
        {
            ["ForwardedHeaders:TrustedProxies:0"] = "dashboard",
        });

        var error = Assert.Throws<InvalidOperationException>(() => api.Server);
        Assert.Contains("'dashboard', which is not an IP address", error.Message);
    }
}
