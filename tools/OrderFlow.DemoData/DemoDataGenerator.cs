using System.Security.Cryptography;
using OrderFlow.Domain.Catalog;
using OrderFlow.Domain.Orders;
using OrderFlow.Domain.Users;

namespace OrderFlow.DemoData;

/// <summary>What the generator produced, ready to be saved.</summary>
public sealed record DemoData(IReadOnlyList<Product> Products, IReadOnlyList<User> Customers, IReadOnlyList<Order> Orders);

/// <summary>
/// Builds a plausible shop history through the domain model (ADR-010): every order is created, paid,
/// shipped, refunded, cancelled or expired by the same methods the API calls, each at a past "now", so
/// the data obeys OrderFlow's state machine. The same seed always gives the same data. All of it is
/// marked as demo data: SKUs start with <see cref="SkuPrefix"/> and emails end with <see cref="EmailDomain"/>.
/// </summary>
public sealed class DemoDataGenerator(int seed)
{
    public const string SkuPrefix = "DEMO-";
    public const string EmailDomain = "@demo.invalid";
    public static readonly TimeSpan PaymentWindow = TimeSpan.FromMinutes(15);

    private static readonly (string Sku, string Name, string Category, decimal Price, int Stock, double Popularity)[] Catalog =
    [
        ("MUG-01", "Stoneware coffee mug", "Kitchen", 349.50m, 140, 1.0),
        ("TUMBLER-01", "Insulated tumbler 500 ml", "Kitchen", 899.00m, 4, 0.8),
        ("KNIFE-01", "Chef's knife 20 cm", "Kitchen", 1499.00m, 25, 0.35),
        ("TEE-01", "Cotton T-shirt", "Clothing", 499.00m, 200, 0.9),
        ("HOODIE-01", "Zip hoodie", "Clothing", 1299.00m, 3, 0.4),
        ("CAP-01", "Baseball cap", "Clothing", 399.00m, 60, 0.5),
        ("NOTE-01", "A5 dotted notebook", "Stationery", 189.00m, 300, 1.2),
        ("PEN-01", "Gel pen set (5)", "Stationery", 149.00m, 0, 0.9),
        ("BAG-01", "Canvas tote bag", "Bags", 599.00m, 35, 0.6),
        ("PACK-01", "Laptop backpack", "Bags", 2499.00m, 12, 0.25),
        ("LAMP-01", "LED desk lamp", "Home", 1799.00m, 2, 0.3),
        ("PLANT-01", "Ceramic plant pot", "Home", 459.00m, 80, 0.45),
    ];

    private static readonly string[] FirstNames = ["Ana", "Ben", "Carla", "Dan", "Ella", "Felix", "Gina", "Hugo", "Iris", "Jon", "Kai", "Lea"];
    private static readonly string[] LastNames = ["Cruz", "Reyes", "Santos", "Garcia", "Mendoza", "Torres", "Lim", "Tan"];

    private readonly Random _random = new(seed);

    /// <param name="nowUtc">The end of the history; nothing is dated after it.</param>
    /// <param name="days">How many days of history to create.</param>
    /// <param name="zone">The shop's time zone: orders are placed between 08:00 and 23:00 local time.</param>
    public DemoData Generate(DateTime nowUtc, int days, TimeZoneInfo zone)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        var start = nowUtc.AddDays(-days - 1);

        var products = Catalog
            .Select(p => new Product(SkuPrefix + p.Sku, p.Name, "Generated demo product.", p.Category, p.Price, p.Stock, start))
            .ToList();
        var weights = Catalog.Select(p => p.Popularity).ToArray();

        var customers = Enumerable.Range(1, 60).Select(i =>
        {
            var name = $"{FirstNames[i % FirstNames.Length]} {LastNames[i % LastNames.Length]}";
            var customer = new User($"customer-{i:D2}{EmailDomain}", name, UserRole.Customer, start);
            customer.SetPasswordHash(UnusablePasswordHash()); // demo customers cannot sign in
            return customer;
        }).ToList();

        var orders = new List<Order>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        for (var d = days - 1; d >= 0; d--)
        {
            var day = today.AddDays(-d);
            var progress = 1.0 - (double)d / days; // the shop grows slowly over the period
            var weekend = day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 1.4 : 1.0;
            var payday = day.Day is 15 or 30 or 31 || day.Day == 1 ? 1.5 : 1.0; // Philippine paydays
            var count = (int)Math.Round((6 + 8 * progress) * weekend * payday * (0.7 + 0.6 * _random.NextDouble()));

            for (var n = 0; n < count; n++)
            {
                var localTime = day.ToDateTime(new TimeOnly(8, 0)).AddMinutes(_random.Next(15 * 60));
                var createdUtc = TimeZoneInfo.ConvertTimeToUtc(localTime, zone);
                if (createdUtc > nowUtc)
                {
                    continue;
                }

                orders.Add(NewOrder(customers[_random.Next(customers.Count)], products, weights, createdUtc, nowUtc));
            }
        }

        return new DemoData(products, customers, orders);
    }

    private Order NewOrder(User customer, List<Product> products, double[] weights, DateTime createdUtc, DateTime nowUtc)
    {
        var lineCount = _random.NextDouble() switch { < 0.65 => 1, < 0.9 => 2, _ => 3 };
        var lines = new List<OrderLineInput>();
        while (lines.Count < lineCount)
        {
            var product = products[PickWeighted(weights)];
            if (lines.All(l => l.ProductId != product.Id))
            {
                var quantity = _random.NextDouble() < 0.8 ? 1 : _random.Next(2, 5);
                lines.Add(new OrderLineInput(product.Id, product.Sku, product.Name, product.Price, quantity));
            }
        }

        var address = new ShippingAddress(customer.FullName, "Demo address", "Quezon City", "1100", "+639000000000");
        var order = new Order(customer.Id, address, lines, createdUtc, PaymentWindow);

        // Each step happens only if its time has already come; recent orders are left mid-way, as in a live shop.
        void Then(DateTime at, Action<DateTime> step)
        {
            if (at <= nowUtc)
            {
                step(at);
            }
        }

        var outcome = _random.NextDouble();
        if (outcome < 0.07)
        {
            Then(createdUtc.AddMinutes(_random.Next(1, 14)), at => order.TransitionTo(OrderStatus.Cancelled, Actor.Customer(customer.Id), at));
        }
        else if (outcome < 0.12)
        {
            Then(createdUtc.AddMinutes(_random.Next(1, 14)), at => order.TransitionTo(OrderStatus.PaymentFailed, Actor.PaymentGateway, at));
        }
        else if (outcome < 0.22)
        {
            Then(order.ExpiresUtc.AddSeconds(30), at => order.TransitionTo(OrderStatus.Expired, "system:expiry", at));
        }
        else
        {
            var paidUtc = createdUtc.AddMinutes(_random.Next(1, 14));
            Then(paidUtc, at => order.MarkPaid($"demo_pay_{order.Id:N}", at));
            if (order.Status != OrderStatus.Paid)
            {
                return order;
            }

            var admin = "admin:demo";
            if (_random.NextDouble() < 0.06)
            {
                Then(paidUtc.AddHours(_random.Next(2, 72)), at => order.TransitionTo(OrderStatus.Refunded, admin, at));
            }
            else
            {
                var shippedUtc = paidUtc.AddHours(_random.Next(12, 36));
                Then(shippedUtc, at => order.Ship("LBC Express", $"DEMO-{_random.Next(100_000, 999_999)}", admin, at));
                Then(shippedUtc.AddDays(_random.Next(2, 5)), at =>
                {
                    if (order.Status == OrderStatus.Shipped)
                    {
                        order.TransitionTo(OrderStatus.Delivered, admin, at);
                    }
                });
            }
        }

        return order;
    }

    private int PickWeighted(double[] weights)
    {
        var target = _random.NextDouble() * weights.Sum();
        for (var i = 0; i < weights.Length; i++)
        {
            target -= weights[i];
            if (target < 0)
            {
                return i;
            }
        }

        return weights.Length - 1;
    }

    /// <summary>Not a hash of any password anyone knows: the 32 random bytes are thrown away.</summary>
    private static string UnusablePasswordHash() => "demo-no-login:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
}
