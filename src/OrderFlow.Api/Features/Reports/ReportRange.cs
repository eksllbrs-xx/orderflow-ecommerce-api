namespace OrderFlow.Api.Features.Reports;

/// <summary>
/// An inclusive range of calendar days in the shop's time zone, and the UTC instants that bound it.
/// Stored timestamps are UTC, so queries filter on <see cref="StartUtc"/> ≤ t &lt; <see cref="EndUtc"/>,
/// which lets MySQL use the index on the timestamp column.
/// </summary>
public sealed record ReportRange(DateOnly From, DateOnly To, DateTime StartUtc, DateTime EndUtc)
{
    public const int MaxDays = 366;
    public const int DefaultDays = 30;

    public int Days => To.DayNumber - From.DayNumber + 1;

    /// <summary>The range of the same length that ends the day before this one starts.</summary>
    public ReportRange Previous(TimeZoneInfo zone) => Create(From.AddDays(-Days), From.AddDays(-1), zone);

    public static ReportRange Create(DateOnly from, DateOnly to, TimeZoneInfo zone) =>
        new(from, to, StartOfDayUtc(from, zone), StartOfDayUtc(to.AddDays(1), zone));

    /// <summary>
    /// Builds the range from optional query values. Missing values default to the last
    /// <see cref="DefaultDays"/> days ending today (in the shop's zone). Returns the errors instead when
    /// the range is backwards or too long.
    /// </summary>
    public static (ReportRange? Range, Dictionary<string, string[]>? Errors) Parse(
        DateOnly? from, DateOnly? to, TimeZoneInfo zone, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var end = to ?? (from is { } f && f.AddDays(DefaultDays - 1) < today ? f.AddDays(DefaultDays - 1) : today);
        var start = from ?? end.AddDays(-(DefaultDays - 1));

        if (start > end)
        {
            return (null, new() { ["from"] = ["'from' must be on or before 'to'."] });
        }

        if (end.DayNumber - start.DayNumber + 1 > MaxDays)
        {
            return (null, new() { ["to"] = [$"A report covers at most {MaxDays} days."] });
        }

        return (Create(start, end, zone), null);
    }

    /// <summary>The UTC instant at which <paramref name="day"/> starts in <paramref name="zone"/>.</summary>
    public static DateTime StartOfDayUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        // In zones whose clocks jump forward at midnight, local midnight may not exist: the day starts
        // at the first valid minute after it.
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
