using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;

namespace ClaimPilot.Domain.Services;

public static class ApplicableVersionRule
{
    // Policy dates supplied without an offset represent UTC civil dates.
    public static DateTime ReferenceDate(DateTime? incidentDate, TimeProvider? clock = null)
        => incidentDate is { } date ? Utc(date) : (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Local
        ? value.ToUniversalTime()
        : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    public static PolicyVersion? Select(IEnumerable<PolicyVersion> versions, DateTime? incidentDate,
        TimeProvider? clock = null)
    {
        var reference = ReferenceDate(incidentDate, clock);
        return versions
            .Where(v => v.Status is PolicyVersionStatus.Active or PolicyVersionStatus.Superseded)
            .Where(v => Utc(v.EffectiveDate) <= reference)
            .OrderByDescending(v => Utc(v.EffectiveDate))
            .ThenByDescending(v => v.Version)
            .FirstOrDefault();
    }
}
