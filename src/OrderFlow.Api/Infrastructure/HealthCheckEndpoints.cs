using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using OrderFlow.Api.Data;
using OrderFlow.Api.Features.Reports;

namespace OrderFlow.Api.Infrastructure;

public static class HealthCheckEndpoints
{
    private const string ReadyTag = "ready";

    public static IServiceCollection AddOrderFlowHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddDbContextCheck<OrderFlowDbContext>("database", tags: [ReadyTag])
            .AddCheck<RedisSetup.RedisHealthCheck>("redis", tags: [ReadyTag], timeout: TimeSpan.FromSeconds(5))
            .AddCheck<TimeZoneHealthCheck>("mysql-time-zone", tags: [ReadyTag], timeout: TimeSpan.FromSeconds(5));
        return services;
    }

    /// <summary>
    /// /health        – liveness: the process is up (no dependencies checked).
    /// /health/ready  – readiness: MySQL and Redis are reachable, MySQL knows the shop's time zone, and the app should receive traffic.
    /// </summary>
    public static IEndpointRouteBuilder MapOrderFlowHealthChecks(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false }).WithTags("Health");
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(ReadyTag) }).WithTags("Health");
        return app;
    }
}
