using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;

namespace ClaimPilot.Domain.Services;

public sealed record PolicyReadinessAssessment(
    bool IsSearchable,
    bool IsAdjudicationReady,
    decimal? ActiveLimit,
    decimal? ActiveDeductible,
    decimal? ActiveCoinsuranceRate,
    string? InsufficiencyReason);

public static class PolicyReadiness
{
    public const string MissingTermsReason =
        "Required structured coverage terms are missing for the applicable policy version. Manual review is required.";

    public const string InvalidTermsReason =
        "Active structured coverage terms contain invalid deductible or coinsurance values. Manual review is required.";

    public static bool IsSearchable(int sectionCount) => sectionCount > 0;

    // No product currently declares uncapped pricing. Use the lowest active positive cap.
    public static decimal? ActiveLimit(IEnumerable<CoverageItem> items) =>
        items.Where(c => c.IsActive && c.Type == CoverageType.Limit && c.Amount > 0)
             .Min(c => c.Amount);

    public static PolicyReadinessAssessment Evaluate(
        IEnumerable<CoverageItem> items,
        int sectionCount = 0,
        bool allowsUncappedCoverage = false)
    {
        var active = items.Where(c => c.IsActive).ToList();
        var searchable = IsSearchable(sectionCount);
        var limit = ActiveLimit(active);

        var deductibles = active.Where(c => c.Type == CoverageType.Deductible).ToList();
        if (deductibles.Any(c => c.Amount is null or < 0m))
            return new(searchable, false, limit, null, null, InvalidTermsReason);

        var coinsurance = active.Where(c => c.Type == CoverageType.Coinsurance).ToList();
        if (coinsurance.Any(c => c.PercentageRate is null or <= 0m or > 1m))
            return new(searchable, false, limit, null, null, InvalidTermsReason);

        var deductible = deductibles.FirstOrDefault()?.Amount;
        var coinsuranceRate = coinsurance.FirstOrDefault()?.PercentageRate;

        if (!allowsUncappedCoverage && !limit.HasValue)
            return new(searchable, false, null, deductible, coinsuranceRate, MissingTermsReason);

        return new(searchable, true, limit, deductible, coinsuranceRate, null);
    }
}
