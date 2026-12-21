using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace OrderFlow.Api.Infrastructure;

/// <summary>
/// Reverse proxies whose <c>X-Forwarded-For</c> header is believed, bound from the "ForwardedHeaders" section (ADR-011).
/// </summary>
public sealed class ProxyOptions
{
    public const string SectionName = "ForwardedHeaders";

    /// <summary>
    /// IP addresses of the proxies in front of the API. Empty (the default) means the API is reached directly,
    /// and the header is ignored: any client could write it.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];
}

public static class ProxySetup
{
    /// <summary>
    /// When trusted proxies are configured, replaces the connection's remote address with the client address
    /// the proxy reported, for requests that come from one of those proxies only. Must run before anything
    /// that reads the client address (rate limiting, request logging).
    /// </summary>
    public static WebApplication UseTrustedProxies(this WebApplication app)
    {
        var proxies = app.Configuration.GetSection(ProxyOptions.SectionName).Get<ProxyOptions>()?.TrustedProxies ?? [];
        if (proxies.Length == 0)
        {
            return app;
        }

        var options = new ForwardedHeadersOptions
        {
            // Only the client address. The proxy-to-API hop is plain HTTP inside the deployment, and nothing here
            // builds absolute URLs, so the scheme and host are left alone.
            ForwardedHeaders = ForwardedHeaders.XForwardedFor,
            // The last entry is the one the trusted proxy wrote. Entries before it came from the client and could be
            // made up, so they are never used.
            ForwardLimit = 1,
        };

        // The defaults trust loopback. Trust exactly what is configured, nothing else.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in proxies)
        {
            if (!IPAddress.TryParse(proxy, out var address))
            {
                throw new InvalidOperationException(
                    $"ForwardedHeaders:TrustedProxies contains '{proxy}', which is not an IP address.");
            }

            options.KnownProxies.Add(address);
        }

        app.UseForwardedHeaders(options);
        return app;
    }
}
