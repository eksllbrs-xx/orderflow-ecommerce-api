using Microsoft.EntityFrameworkCore;
using MySql.Data.MySqlClient;
using OrderFlow.Api.Data;
using OrderFlow.DemoData;

// Fills a LOCAL OrderFlow database with generated demo data for the reports and the dashboard.
//
//   dotnet run --project tools/OrderFlow.DemoData -- --yes-write-demo-data [--days 120] [--seed 42] [--allow-host mysql]
//
// The connection string comes from ConnectionStrings__OrderFlowDb, as for the API.

const string ConfirmFlag = "--yes-write-demo-data";
string[] localHosts = ["localhost", "127.0.0.1", "::1"];

var options = ParseArgs(args);
if (options is null || !options.Confirmed)
{
    Console.Error.WriteLine($"""
        Writes generated demo products, customers and orders into a local OrderFlow database.
        Usage: OrderFlow.DemoData {ConfirmFlag} [--days 120] [--seed 42] [--allow-host <host>]
        Reads the database from the ConnectionStrings__OrderFlowDb environment variable.
        Only localhost is accepted unless --allow-host names the database host (e.g. a Compose service).
        """);
    return 2;
}

var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__OrderFlowDb");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Set ConnectionStrings__OrderFlowDb to the local database first.");
    return 2;
}

var host = new MySqlConnectionStringBuilder(connectionString).Server;
if (!localHosts.Contains(host, StringComparer.OrdinalIgnoreCase) && !string.Equals(host, options.AllowedHost, StringComparison.OrdinalIgnoreCase))
{
    Console.Error.WriteLine($"Refusing to write demo data to '{host}': only localhost, or the host named with --allow-host.");
    return 2;
}

var zone = TimeZoneInfo.FindSystemTimeZoneById(Environment.GetEnvironmentVariable("Reports__TimeZone") ?? "Asia/Manila");
var db = new OrderFlowDbContext(new DbContextOptionsBuilder<OrderFlowDbContext>().UseMySQL(connectionString).Options);
await using (db)
{
    await db.Database.MigrateAsync();
    if (await db.Products.AnyAsync(p => p.Sku.StartsWith(DemoDataGenerator.SkuPrefix)))
    {
        Console.Error.WriteLine("This database already has demo data; nothing was written.");
        return 1;
    }

    var data = new DemoDataGenerator(options.Seed).Generate(DateTime.UtcNow, options.Days, zone);
    db.Products.AddRange(data.Products);
    db.Users.AddRange(data.Customers);
    db.Orders.AddRange(data.Orders);
    await db.SaveChangesAsync();

    var byStatus = data.Orders.GroupBy(o => o.Status).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}");
    Console.WriteLine($"Wrote {data.Products.Count} products, {data.Customers.Count} customers and {data.Orders.Count} orders " +
        $"over {options.Days} days to {host}: {string.Join(", ", byStatus)}.");
}

return 0;

static Options? ParseArgs(string[] args)
{
    var result = new Options();
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case ConfirmFlag:
                result = result with { Confirmed = true };
                break;
            case "--days" when i + 1 < args.Length && int.TryParse(args[i + 1], out var days) && days is >= 1 and <= 730:
                result = result with { Days = days };
                i++;
                break;
            case "--seed" when i + 1 < args.Length && int.TryParse(args[i + 1], out var seed):
                result = result with { Seed = seed };
                i++;
                break;
            case "--allow-host" when i + 1 < args.Length:
                result = result with { AllowedHost = args[i + 1] };
                i++;
                break;
            default:
                return null;
        }
    }

    return result;
}

internal sealed record Options(bool Confirmed = false, int Days = 120, int Seed = 42, string? AllowedHost = null);
