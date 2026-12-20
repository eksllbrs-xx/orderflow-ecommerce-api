using System.ComponentModel.DataAnnotations;

namespace OrderFlow.Api.Features.Reports;

/// <summary>Report settings, bound from the "Reports" configuration section.</summary>
public sealed class ReportOptions : IValidatableObject
{
    public const string SectionName = "Reports";

    /// <summary>
    /// The shop's time zone (IANA id). Reports count calendar days in this zone, so an order paid at
    /// 23:30 Manila time belongs to that Manila day, not to the next UTC day.
    /// </summary>
    [Required]
    public string TimeZone { get; set; } = "Asia/Manila";

    public TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById(TimeZone);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone ?? "", out var zone) || !zone.HasIanaId)
        {
            yield return new ValidationResult($"'{TimeZone}' is not an IANA time zone id such as Asia/Manila.", [nameof(TimeZone)]);
        }
    }
}
