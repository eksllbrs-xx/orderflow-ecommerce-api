using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace OrderFlow.Api.Features.Reports;

/// <summary>
/// Readiness: MySQL can convert timestamps to the shop's time zone. Without MySQL's time-zone tables
/// CONVERT_TZ returns NULL and sales-by-day would come back empty, so the API reports itself not ready
/// instead (ADR-010).
/// </summary>
public sealed class TimeZoneHealthCheck(ReportQueries queries, IOptions<ReportOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var zone = options.Value.TimeZone;
        return await queries.CanConvertToAsync(zone, cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy($"MySQL cannot convert to time zone '{zone}': load its time-zone tables (mysql_tzinfo_to_sql).");
    }
}
