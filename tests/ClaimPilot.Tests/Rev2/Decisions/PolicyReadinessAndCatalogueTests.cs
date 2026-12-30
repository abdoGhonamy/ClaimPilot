using FluentAssertions;
using Microsoft.AspNetCore.Mvc;

using ClaimPilot.API.Dtos;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;

namespace ClaimPilot.Tests.Rev2.Decisions;

public sealed class PolicyReadinessAndCatalogueTests
{
    private static PolicyChunk SampleSection(PolicyVersion version, string section = "Limits of Liability") => new()
    {
        Id = Guid.NewGuid(),
        PolicyVersionId = version.Id,
        PolicyVersion = version,
        Section = section,
        Clause = "1.1",
        Page = 1,
        Content = "Collision coverage applies up to the scheduled limit after deductible.",
        ContentHash = Guid.NewGuid().ToString("N")
    };

    private static CoverageItem Coverage(
        PolicyVersion version,
        CoverageType type,
        decimal? amount = null,
        decimal? rate = null,
        bool isActive = true,
        string? code = null) => new()
    {
        Id = Guid.NewGuid(),
        PolicyVersionId = version.Id,
        PolicyVersion = version,
        Code = code ?? type.ToString().ToUpperInvariant(),
        Name = type.ToString(),
        Type = type,
        Amount = amount,
        PercentageRate = rate,
        IsActive = isActive
    };

    private static (Policy Policy, PolicyVersion Version) NewPolicyVersion(string productLine = "AUTO")
    {
        var policy = new Policy
        {
            Id = Guid.NewGuid(),
            PolicyNumber = "AUT-REV2",
            ProductLine = productLine,
            Name = "Rev2 Auto Policy",
            Status = PolicyStatus.Active
        };
        var version = new PolicyVersion
        {
            Id = Guid.NewGuid(),
            PolicyId = policy.Id,
            Policy = policy,
            Version = 1,
            EffectiveDate = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = PolicyVersionStatus.Active
        };
        policy.Versions.Add(version);
        return (policy, version);
    }

    [Fact]
    public void ReadinessFlags_AreIndependentAndComputed()
    {
        var (policy, version) = NewPolicyVersion();

        // Searchable text without structured coverage:
        var textOnly = PolicyReadiness.Evaluate(
            new[] { SampleSection(version) },
            Array.Empty<CoverageItem>(),
            policy.ProductLine);
        textOnly.IsSearchable.Should().BeTrue();
        textOnly.IsAdjudicationReady.Should().BeFalse();

        // Structured valid limit without text sections:
        var termsOnly = PolicyReadiness.Evaluate(
            Array.Empty<PolicyChunk>(),
            new[] { Coverage(version, CoverageType.Limit, amount: 5_000m) },
            policy.ProductLine);
        termsOnly.IsSearchable.Should().BeFalse();
        termsOnly.IsAdjudicationReady.Should().BeTrue();
    }

    [Fact]
    public void ConservativeDefault_RejectsDeductibleOnly_CoinsuranceOnly_Inactive_AndNullOrZeroLimits()
    {
        var (policy, version) = NewPolicyVersion();
        var chunks = new[] { SampleSection(version) };

        var deductibleOnly = PolicyReadiness.Evaluate(
            chunks,
            new[] { Coverage(version, CoverageType.Deductible, amount: 500m) },
            policy.ProductLine);
        deductibleOnly.IsAdjudicationReady.Should().BeFalse();

        var coinsuranceOnly = PolicyReadiness.Evaluate(
            chunks,
            new[] { Coverage(version, CoverageType.Coinsurance, rate: 0.8m) },
            policy.ProductLine);
        coinsuranceOnly.IsAdjudicationReady.Should().BeFalse();

        var deductibleAndCoinsuranceNoLimit = PolicyReadiness.Evaluate(
            chunks,
            new[]
            {
                Coverage(version, CoverageType.Deductible, amount: 500m),
                Coverage(version, CoverageType.Coinsurance, rate: 0.8m)
            },
            policy.ProductLine);
        deductibleAndCoinsuranceNoLimit.IsAdjudicationReady.Should().BeFalse();

        var inactiveLimit = PolicyReadiness.Evaluate(
            chunks,
            new[] { Coverage(version, CoverageType.Limit, amount: 5_000m, isActive: false) },
            policy.ProductLine);
        inactiveLimit.IsAdjudicationReady.Should().BeFalse();

        var nullLimit = PolicyReadiness.Evaluate(
            chunks,
            new[] { Coverage(version, CoverageType.Limit, amount: null, isActive: true) },
            policy.ProductLine);
        nullLimit.IsAdjudicationReady.Should().BeFalse();

        var zeroLimit = PolicyReadiness.Evaluate(
            chunks,
            new[] { Coverage(version, CoverageType.Limit, amount: 0m, isActive: true) },
            policy.ProductLine);
        zeroLimit.IsAdjudicationReady.Should().BeFalse();
    }

    [Fact]
    public void ExplicitUncappedProductRule_HonorsConfiguredUncappedProducts_WithValidPricingTerm()
    {
        var (_, version) = NewPolicyVersion(productLine: "STATUTORY_MEDICAL");
        var chunks = new[] { SampleSection(version) };
        var uncappedLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "STATUTORY_MEDICAL" };

        // Empty terms remain NOT ready even when product line is uncapped:
        PolicyReadiness.Evaluate(chunks, Array.Empty<CoverageItem>(), "STATUTORY_MEDICAL", uncappedLines)
            .IsAdjudicationReady.Should().BeFalse();

        // Uncapped product line + active valid deductible/coinsurance IS ready:
        var byLine = PolicyReadiness.Evaluate(
            chunks,
            new[] { Coverage(version, CoverageType.Deductible, amount: 250m) },
            "STATUTORY_MEDICAL",
            uncappedLines);
        byLine.IsAdjudicationReady.Should().BeTrue();
        byLine.IsUncappedProduct.Should().BeTrue();

        // Explicit UNCAPPED_PRODUCT condition item + coinsurance IS ready:
        var byCondition = PolicyReadiness.Evaluate(
            chunks,
            new[]
            {
                Coverage(version, CoverageType.Condition, code: PolicyReadiness.UncappedProductConditionCode),
                Coverage(version, CoverageType.Coinsurance, rate: 0.9m)
            },
            "HEALTH");
        byCondition.IsAdjudicationReady.Should().BeTrue();
        byCondition.IsUncappedProduct.Should().BeTrue();
    }

    [Fact]
    public async Task PoliciesController_ExposesReadinessFlags_AndSeedsUsingVersionForeignKeyWithNullNavigation()
    {
        var harness = new CarbonWorkspaceHarness();
        var (policy, version) = NewPolicyVersion();
        version.Chunks.Add(SampleSection(version));
        harness.Policies.SeedPolicy(policy);

        var controller = harness.BuildPoliciesController();

        // Before structured seeding: searchable = true, adjudicationReady = false
        var beforeResult = await controller.Get(policy.PolicyNumber, CancellationToken.None);
        var beforeDetail = beforeResult.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PolicyDetailDto>().Subject;

        var beforeWording = beforeDetail.Wordings.Should().ContainSingle().Subject;
        beforeWording.IsSearchable.Should().BeTrue();
        beforeWording.IsAdjudicationReady.Should().BeFalse();

        // Seed structured coverage and exclusions via PoliciesController:
        var seedRequest = new SeedStructuredDataRequest(
            new[]
            {
                new CoverageSeedItemDto("DEDUCTIBLE", "Collision Deductible", "Deductible", 500m, null, "Flat deductible"),
                new CoverageSeedItemDto("LIMIT", "Collision Limit", "Limit", 5_000m, null, "Per-claim limit")
            },
            new[]
            {
                new ExclusionSeedItemDto("EX-14", "Racing", "Any vehicle used in a speed contest or race is not covered.")
            });

        var seedResult = await controller.SeedStructuredData(policy.PolicyNumber, 1, seedRequest, CancellationToken.None);
        seedResult.Result.Should().BeOfType<OkObjectResult>();

        // Verify FK binding contract for Neon coordination: PolicyVersionId is set, navigation is null!
        harness.Policies.LastSeededCoverageEntities.Should().HaveCount(2);
        harness.Policies.LastSeededCoverageEntities.Should().OnlyContain(c =>
            c.PolicyVersionId == version.Id && ReferenceEquals(c.PolicyVersion, null));
        harness.Policies.LastSeededExclusionEntities.Should().ContainSingle(e =>
            e.PolicyVersionId == version.Id && ReferenceEquals(e.PolicyVersion, null));

        // After structured seeding: both searchable and adjudicationReady are true
        var afterResult = await controller.Get(policy.PolicyNumber, CancellationToken.None);
        var afterDetail = afterResult.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<PolicyDetailDto>().Subject;

        var afterWording = afterDetail.Wordings.Should().ContainSingle().Subject;
        afterWording.IsSearchable.Should().BeTrue();
        afterWording.IsAdjudicationReady.Should().BeTrue();
    }
}
