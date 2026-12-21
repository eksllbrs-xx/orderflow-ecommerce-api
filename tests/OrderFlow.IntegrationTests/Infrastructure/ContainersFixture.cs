using MySql.Data.MySqlClient;
using Testcontainers.MySql;
using Testcontainers.Redis;

[assembly: AssemblyFixture(typeof(OrderFlow.IntegrationTests.Infrastructure.ContainersFixture))]

namespace OrderFlow.IntegrationTests.Infrastructure;

/// <summary>
/// Starts one real MySQL server and one real Redis server in Docker for the whole test run.
/// Each test app gets its own fresh MySQL database, so tests cannot affect each other's data.
/// </summary>
public sealed class ContainersFixture : IAsyncLifetime
{
    private readonly MySqlContainer _mySql = new MySqlBuilder("mysql:8.4")
        .WithUsername("root") // root may create a separate database per test app
        .WithCommand("--max-connections=1000") // many test apps, each with its own connection pool, run in parallel
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:8.2").Build();

    public string RedisConnectionString => _redis.GetConnectionString();

    /// <summary>Connection string for a brand-new, uniquely named database (created by EF migrations).</summary>
    public string NewDatabaseConnectionString() =>
        new MySqlConnectionStringBuilder(_mySql.GetConnectionString())
        {
            Database = $"orderflow_{Guid.NewGuid():N}",
            // No TLS to this local, throwaway server. MySql.Data 26.10 keeps per-connection-string TLS state in
            // static dictionaries that are not safely shared between threads (Ssl.StartSSLAsync), and many test
            // apps, each with a new connection string, open their first connection at the same moment. One CI run
            // failed with "Operations that change non-concurrent collections must have exclusive access" there.
            SslMode = MySqlSslMode.Disabled,
        }.ConnectionString;

    public async ValueTask InitializeAsync() => await Task.WhenAll(_mySql.StartAsync(), _redis.StartAsync());

    public async ValueTask DisposeAsync()
    {
        await _mySql.DisposeAsync();
        await _redis.DisposeAsync();
    }
}
