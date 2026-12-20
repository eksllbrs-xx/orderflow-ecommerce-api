using OrderFlow.Api.Features.Reports;

namespace OrderFlow.UnitTests.Reports;

public class ReportRangeTests
{
    private static readonly TimeZoneInfo Manila = TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // 20 Dec 2026, 01:30 in Manila (still 19 Dec in UTC).
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 17, 30, 0, TimeSpan.Zero);

    private static DateOnly D(int month, int day, int year = 2026) => new(year, month, day);

    [Fact]
    public void A_Manila_day_starts_at_16_00_UTC_the_day_before()
    {
        var range = ReportRange.Create(D(12, 20), D(12, 20), Manila);

        Assert.Equal(new DateTime(2026, 12, 19, 16, 0, 0, DateTimeKind.Utc), range.StartUtc);
        Assert.Equal(new DateTime(2026, 12, 20, 16, 0, 0, DateTimeKind.Utc), range.EndUtc);
        Assert.Equal(1, range.Days);
    }

    [Fact]
    public void Without_dates_a_report_covers_the_last_30_days_ending_today_in_the_shop_time_zone()
    {
        var (range, errors) = ReportRange.Parse(null, null, Manila, Now);

        Assert.Null(errors);
        Assert.Equal((D(11, 21), D(12, 20), 30), (range!.From, range.To, range.Days)); // today is 20 Dec in Manila, not 19 Dec
    }

    [Fact]
    public void With_only_from_the_range_is_30_days_long_but_never_ends_after_today()
    {
        Assert.Equal((D(10, 1), D(10, 30)), Pick(ReportRange.Parse(D(10, 1), null, Manila, Now)));
        Assert.Equal((D(12, 10), D(12, 20)), Pick(ReportRange.Parse(D(12, 10), null, Manila, Now)));
    }

    [Fact]
    public void With_only_to_the_range_is_the_30_days_ending_then()
    {
        Assert.Equal((D(1, 2), D(1, 31)), Pick(ReportRange.Parse(null, D(1, 31), Manila, Now)));
    }

    [Fact]
    public void From_after_to_is_rejected()
    {
        var (range, errors) = ReportRange.Parse(D(12, 2), D(12, 1), Manila, Now);

        Assert.Null(range);
        Assert.Contains("from", errors!.Keys);
    }

    [Fact]
    public void A_range_is_at_most_366_days()
    {
        Assert.NotNull(ReportRange.Parse(D(1, 1, 2024), D(12, 31, 2024), Manila, Now).Range); // leap year: exactly 366 days

        var (range, errors) = ReportRange.Parse(D(1, 1, 2025), D(1, 2, 2026), Manila, Now);
        Assert.Null(range);
        Assert.Contains("to", errors!.Keys);
    }

    [Fact]
    public void The_previous_range_has_the_same_length_and_ends_the_day_before()
    {
        var range = ReportRange.Create(D(12, 1), D(12, 7), Manila);

        var previous = range.Previous(Manila);

        Assert.Equal((D(11, 24), D(11, 30), 7), (previous.From, previous.To, previous.Days));
        Assert.Equal(range.StartUtc, previous.EndUtc); // no gap and no overlap
    }

    [Fact]
    public void Day_boundaries_follow_daylight_saving_time_in_zones_that_have_it()
    {
        // New York moved its clocks forward at 02:00 on 8 March 2026: that day has 23 hours.
        var range = ReportRange.Create(D(3, 8), D(3, 8), NewYork);

        Assert.Equal(new DateTime(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc), range.StartUtc);  // midnight EST (UTC-5)
        Assert.Equal(new DateTime(2026, 3, 9, 4, 0, 0, DateTimeKind.Utc), range.EndUtc);    // midnight EDT (UTC-4)
        Assert.Equal(TimeSpan.FromHours(23), range.EndUtc - range.StartUtc);
    }

    [Theory]
    [InlineData("Asia/Manila", true)]
    [InlineData("Europe/Berlin", true)]
    [InlineData("Mars/Olympus_Mons", false)]
    [InlineData("", false)]
    public void Only_IANA_time_zones_are_accepted(string zone, bool valid)
    {
        var options = new ReportOptions { TimeZone = zone };

        var errors = options.Validate(new System.ComponentModel.DataAnnotations.ValidationContext(options)).ToList();

        Assert.Equal(valid, errors.Count == 0);
    }

    private static (DateOnly From, DateOnly To) Pick((ReportRange? Range, Dictionary<string, string[]>? Errors) result) =>
        (result.Range!.From, result.Range.To);
}
