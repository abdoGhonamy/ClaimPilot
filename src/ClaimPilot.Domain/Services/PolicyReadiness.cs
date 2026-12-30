using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;

namespace ClaimPilot.Domain.Services;

/// <summary>
/// Computed readiness snapshot for a policy wording version.
/// Searchability (text sections exist) and adjudication readiness (structured
/// pricing coverage requirements are met) are independent and never inferred
/// from one another.
/// </summary>
public sealed record PolicyReadinessResult(
    bool IsSearchable,
    bool IsAdjudicationReady,
    bool IsUncappedProduct = false,
    string? InsufficiencyReason = null);

/// <summary>
/// Pure domain readiness rule shared by policy catalogue responses and the
/// adjudication orchestrator.
///
/// Working assumption (Rev 2 conservative definition):
/// - <c>IsSearchable</c> is true when at least one non-empty section chunk exists.
/// - <c>IsAdjudicationReady</c> requires an active <see cref="CoverageType.Limit"/>
///   with a positive amount (&gt; 0), plus no malformed active pricing rows.
///   A deductible or coinsurance term alone is insufficient.
/// - Explicitly supported uncapped product rules are honored when opted into via
///   <paramref name="allowUncappedProduct"/>, <paramref name="uncappedProductLines"/>,
///   or an active <see cref="UncappedProductConditionCode"/> condition alongside at
///   least one valid active pricing term (deductible or coinsurance).
/// </summary>
public static class PolicyReadiness
{
    public const string UncappedProductConditionCode = "UNCAPPED_PRODUCT";

    /// <summary>
    /// Product lines treated as uncapped by default. Empty under the conservative
    /// Rev 2 working assumption; kept isolated here for future product configuration.
    /// </summary>
    public static IReadOnlySet<string> DefaultUncappedProductLines { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static bool ComputeIsSearchable(IEnumerable<PolicyChunk>? sections)
        => sections is not null && sections.Any(s => s is not null && !string.IsNullOrWhiteSpace(s.Content));

    public static bool ComputeIsSearchable(int sectionCount)
        => sectionCount > 0;

    public static PolicyReadinessResult Evaluate(
        IEnumerable<PolicyChunk>? sections,
        IEnumerable<CoverageItem>? coverageItems,
        string? productLine = null,
        IReadOnlySet<string>? uncappedProductLines = null,
        bool allowUncappedProduct = false)
    {
        var isSearchable = ComputeIsSearchable(sections);
        return EvaluateCore(isSearchable, coverageItems, productLine, uncappedProductLines, allowUncappedProduct);
    }

    public static PolicyReadinessResult Evaluate(
        int sectionCount,
        IEnumerable<CoverageItem>? coverageItems,
        string? productLine = null,
        IReadOnlySet<string>? uncappedProductLines = null,
        bool allowUncappedProduct = false)
    {
        var isSearchable = ComputeIsSearchable(sectionCount);
        return EvaluateCore(isSearchable, coverageItems, productLine, uncappedProductLines, allowUncappedProduct);
    }

    private static PolicyReadinessResult EvaluateCore(
        bool isSearchable,
        IEnumerable<CoverageItem>? coverageItems,
        string? productLine,
        IReadOnlySet<string>? uncappedProductLines,
        bool allowUncappedProduct)
    {
        var allItems = coverageItems?.Where(c => c is not null).ToList() ?? new List<CoverageItem>();
        var activeItems = allItems.Where(c => c.IsActive).ToList();

        if (activeItems.Count == 0)
        {
            var reason = allItems.Count > 0
                ? "Structured coverage terms exist for the applicable policy version, but none are active; manual review is required."
                : "Required structured coverage terms are missing for the applicable policy version; manual review is required.";
            return new PolicyReadinessResult(isSearchable, IsAdjudicationReady: false, IsUncappedProduct: false, reason);
        }

        // Reject malformed active pricing rows regardless of cap mode.
        var hasInvalidDeductible = activeItems.Any(c =>
            c.Type == CoverageType.Deductible && (c.Amount is null || c.Amount < 0m));
        var hasInvalidCoinsurance = activeItems.Any(c =>
            c.Type == CoverageType.Coinsurance && (c.PercentageRate is null || c.PercentageRate <= 0m || c.PercentageRate > 1m));
        var activeLimits = activeItems.Where(c => c.Type == CoverageType.Limit).ToList();
        var hasValidActiveLimit = activeLimits.Any(c => c.Amount is > 0m);
        var hasInvalidActiveLimit = activeLimits.Any(c => c.Amount is null || c.Amount <= 0m);

        if (hasInvalidDeductible || hasInvalidCoinsurance)
        {
            return new PolicyReadinessResult(
                isSearchable,
                IsAdjudicationReady: false,
                IsUncappedProduct: false,
                "Active structured deductible or coinsurance terms contain invalid values; manual review is required.");
        }

        var isUncapped = IsExplicitUncappedProduct(productLine, activeItems, uncappedProductLines, allowUncappedProduct);

        if (hasInvalidActiveLimit && !hasValidActiveLimit)
        {
            return new PolicyReadinessResult(
                isSearchable,
                IsAdjudicationReady: false,
                IsUncappedProduct: isUncapped,
                "The applicable policy version has a coverage limit without a valid positive amount; manual review is required.");
        }

        if (hasValidActiveLimit)
        {
            return new PolicyReadinessResult(isSearchable, IsAdjudicationReady: true, IsUncappedProduct: isUncapped, InsufficiencyReason: null);
        }

        if (isUncapped)
        {
            var hasValidPricingTerm = activeItems.Any(c =>
                (c.Type == CoverageType.Deductible && c.Amount is >= 0m) ||
                (c.Type == CoverageType.Coinsurance && c.PercentageRate is > 0m and <= 1m));

            if (hasValidPricingTerm)
            {
                return new PolicyReadinessResult(isSearchable, IsAdjudicationReady: true, IsUncappedProduct: true, InsufficiencyReason: null);
            }

            return new PolicyReadinessResult(
                isSearchable,
                IsAdjudicationReady: false,
                IsUncappedProduct: true,
                "Uncapped product rule is enabled, but structured deductible or coinsurance terms are missing; manual review is required.");
        }

        return new PolicyReadinessResult(
            isSearchable,
            IsAdjudicationReady: false,
            IsUncappedProduct: false,
            "An active positive coverage limit is required for automated payout calculation on this policy version; manual review is required.");
    }

    private static bool IsExplicitUncappedProduct(
        string? productLine,
        IReadOnlyList<CoverageItem> activeItems,
        IReadOnlySet<string>? uncappedProductLines,
        bool allowUncappedProduct)
    {
        if (allowUncappedProduct)
            return true;

        var configuredLines = uncappedProductLines ?? DefaultUncappedProductLines;
        if (!string.IsNullOrWhiteSpace(productLine) && configuredLines.Contains(productLine.Trim()))
            return true;

        return activeItems.Any(c =>
            c.Type == CoverageType.Condition &&
            (string.Equals(c.Code?.Trim(), UncappedProductConditionCode, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(c.Code?.Trim(), "UNCAPPED", StringComparison.OrdinalIgnoreCase)));
    }
}
