using System.Text.Json;

using FluentAssertions;
using Microsoft.AspNetCore.Mvc;

using ClaimPilot.API.Dtos;
using ClaimPilot.Application.Interfaces.Adjudication;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;

namespace ClaimPilot.Tests.Rev2.Decisions;

public sealed class AdjudicationReadinessAcceptanceTests
{
    private static (Policy Policy, PolicyVersion V1, PolicyVersion V2) BuildPolicyWithReadyV1AndIngestedTextOnlyV2()
    {
        var policy = new Policy
        {
            Id = Guid.NewGuid(),
            PolicyNumber = "AUT-2022",
            ProductLine = "AUTO",
            Name = "DriveRight Collision & Comprehensive",
            Status = PolicyStatus.Active
        };

        var v1 = new PolicyVersion
        {
            Id = Guid.NewGuid(),
            PolicyId = policy.Id,
            Policy = policy,
            Version = 1,
            EffectiveDate = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = PolicyVersionStatus.Superseded
        };
        v1.CoverageItems.Add(new CoverageItem
        {
            Id = Guid.NewGuid(),
            PolicyVersionId = v1.Id,
            PolicyVersion = v1,
            Code = "DEDUCTIBLE",
            Name = "Deductible",
            Type = CoverageType.Deductible,
            Amount = 500m,
            IsActive = true
        });
        v1.CoverageItems.Add(new CoverageItem
        {
            Id = Guid.NewGuid(),
            PolicyVersionId = v1.Id,
            PolicyVersion = v1,
            Code = "LIMIT",
            Name = "Coverage Limit",
            Type = CoverageType.Limit,
            Amount = 5_000m,
            IsActive = true
        });

        var v2 = new PolicyVersion
        {
            Id = Guid.NewGuid(),
            PolicyId = policy.Id,
            Policy = policy,
            Version = 2,
            EffectiveDate = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            SupersedesVersionId = v1.Id,
            Status = PolicyVersionStatus.Active
        };
        v2.Chunks.Add(new PolicyChunk
        {
            Id = Guid.NewGuid(),
            PolicyVersionId = v2.Id,
            PolicyVersion = v2,
            Section = "Insuring Agreement",
            Clause = "1.1",
            Page = 2,
            Content = "Ingested 2025 collision wording text awaiting structured pricing terms.",
            ContentHash = Guid.NewGuid().ToString("N")
        });

        policy.Versions.Add(v1);
        policy.Versions.Add(v2);
        return (policy, v1, v2);
    }

    [Fact]
    public async Task PositiveClaim_WithTextAndNoTerms_RoutesToManualReview_WithNullProposal_NoFallbackToOlderVersion_AndNoLetter()
    {
        var harness = new CarbonWorkspaceHarness();
        var (policy, v1, v2) = BuildPolicyWithReadyV1AndIngestedTextOnlyV2();
        harness.Policies.SeedPolicy(policy);

        // Incident date is in 2026 -> v2 applies, even though v1 has full coverage terms!
        var claim = harness.AddClaim("AUT-2022", new DateTime(2026, 2, 10), 10_000m);

        var runResult = await harness.Orchestrator.RunAsync(claim.Id, "corr-missing-terms", CancellationToken.None);

        // Version stays pinned to v2 — no silent fallback to v1:
        runResult.PolicyVersionId.Should().Be(v2.Id);
        runResult.PolicyVersionId.Should().NotBe(v1.Id);
        runResult.PolicyVersion.Should().Be(2);
        runResult.ReviewRequired.Should().BeTrue();
        runResult.ProposedPayout.Should().BeNull();
        runResult.AnomalySummary.Should().Contain(a => a.StartsWith("missing_structured_coverage:"));

        // Queue item carries null ProposedAmount and InsufficientInformation draft:
        runResult.ApprovalItemId.Should().NotBeNull();
        var detail = await harness.QueueReader.GetAsync(runResult.ApprovalItemId!.Value, CancellationToken.None);
        detail.Should().NotBeNull();
        detail!.ProposedAmount.Should().BeNull();

        using var draftDoc = JsonDocument.Parse(detail.CurrentDraftJson!);
        draftDoc.RootElement.GetProperty("decision").GetString().Should().Be("InsufficientInformation");
        draftDoc.RootElement.GetProperty("proposed_amount").ValueKind.Should().Be(JsonValueKind.Null);
        var rationale = draftDoc.RootElement.GetProperty("rationale").GetString()!;
        rationale.Should().ContainEquivalentOf("manual review");
        rationale.Should().NotContain("$10,000").And.NotContain("10000").And.NotContain("$5,000");

        // Persisted draft Decision is InsufficientInformation, non-final, and NO letter exists:
        var decision = await harness.Claims.GetDecisionForRunAsync(runResult.RunId, CancellationToken.None);
        decision.Should().NotBeNull();
        decision!.DecisionType.Should().Be(DecisionType.InsufficientInformation);
        decision.ApprovedAmount.Should().BeNull();
        decision.IsFinal.Should().BeFalse();
        harness.Claims.Letters.Should().BeEmpty();

        // Review explanation surfaces both the missing_structured_coverage trace step and visible warning:
        var reviewController = harness.BuildReviewController("adjuster", "Adjuster");
        var explanationAction = await reviewController.Explanation(detail.Id, CancellationToken.None);
        var explanation = explanationAction.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<ReviewExplanationDto>().Subject;

        explanation.ComputationSteps.Should().ContainSingle(s => s.Step == "missing_structured_coverage" && s.Amount == null);
        explanation.InsufficiencyReason.Should().NotBeNullOrWhiteSpace();
        explanation.Anomalies.Should().Contain(a => a.Type == "missing_structured_coverage" && a.Severity == "Warning");
    }

    [Theory]
    [InlineData("deductible_only")]
    [InlineData("coinsurance_only")]
    [InlineData("inactive_limit")]
    [InlineData("null_limit")]
    public async Task IncompleteCoverageVariants_AllProduceManualReviewWithNullProposal(string variant)
    {
        var harness = new CarbonWorkspaceHarness();
        var (policy, _, v2) = BuildPolicyWithReadyV1AndIngestedTextOnlyV2();
        harness.Policies.SeedPolicy(policy);

        CoverageItem[] items = variant switch
        {
            "deductible_only" => new[]
            {
                new CoverageItem
                {
                    Id = Guid.NewGuid(),
                    PolicyVersionId = v2.Id,
                    PolicyVersion = v2,
                    Code = "DEDUCTIBLE",
                    Name = "Deductible",
                    Type = CoverageType.Deductible,
                    Amount = 500m,
                    IsActive = true
                }
            },
            "coinsurance_only" => new[]
            {
                new CoverageItem
                {
                    Id = Guid.NewGuid(),
                    PolicyVersionId = v2.Id,
                    PolicyVersion = v2,
                    Code = "COINSURANCE",
                    Name = "Coinsurance",
                    Type = CoverageType.Coinsurance,
                    PercentageRate = 0.8m,
                    IsActive = true
                }
            },
            "inactive_limit" => new[]
            {
                new CoverageItem
                {
                    Id = Guid.NewGuid(),
                    PolicyVersionId = v2.Id,
                    PolicyVersion = v2,
                    Code = "LIMIT",
                    Name = "Inactive Limit",
                    Type = CoverageType.Limit,
                    Amount = 10_000m,
                    IsActive = false
                }
            },
            "null_limit" => new[]
            {
                new CoverageItem
                {
                    Id = Guid.NewGuid(),
                    PolicyVersionId = v2.Id,
                    PolicyVersion = v2,
                    Code = "LIMIT",
                    Name = "Unpriced Limit",
                    Type = CoverageType.Limit,
                    Amount = null,
                    IsActive = true
                }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };

        // Note: repository stores raw rows; for inactive_limit test we verify both direct readiness and orchestrator:
        PolicyReadiness.Evaluate(v2.Chunks, items, policy.ProductLine).IsAdjudicationReady.Should().BeFalse();
        harness.Policies.SetCoverage(v2.Id, items);

        var claim = harness.AddClaim("AUT-2022", new DateTime(2026, 3, 1), 8_500m);
        var runResult = await harness.Orchestrator.RunAsync(claim.Id, $"corr-{variant}", CancellationToken.None);

        runResult.PolicyVersion.Should().Be(2);
        runResult.ProposedPayout.Should().BeNull();
        var detail = await harness.QueueReader.GetAsync(runResult.ApprovalItemId!.Value, CancellationToken.None);
        detail!.ProposedAmount.Should().BeNull();

        using var draftDoc = JsonDocument.Parse(detail.CurrentDraftJson!);
        draftDoc.RootElement.GetProperty("decision").GetString().Should().Be("InsufficientInformation");
        draftDoc.RootElement.GetProperty("proposed_amount").ValueKind.Should().Be(JsonValueKind.Null);
        harness.Claims.Letters.Should().BeEmpty();
    }

    [Fact]
    public async Task ReadyPolicy_Claim6200_Deductible500_Cap5000_Yields5000()
    {
        var harness = new CarbonWorkspaceHarness();
        var (policy, v1, _) = BuildPolicyWithReadyV1AndIngestedTextOnlyV2();
        harness.Policies.SeedPolicy(policy);

        // Incident in 2023 selects v1 (Deductible = 500, Limit = 5,000)
        var claim = harness.AddClaim("AUT-2022", new DateTime(2023, 3, 10), 6_200m);
        var runResult = await harness.Orchestrator.RunAsync(claim.Id, "corr-ready-v1", CancellationToken.None);

        runResult.PolicyVersionId.Should().Be(v1.Id);
        runResult.PolicyVersion.Should().Be(1);
        runResult.ProposedPayout.Should().Be(5_000m);
        runResult.AnomalySummary.Should().NotContain(a => a.StartsWith("missing_structured_coverage:"));

        var detail = await harness.QueueReader.GetAsync(runResult.ApprovalItemId!.Value, CancellationToken.None);
        detail!.ProposedAmount.Should().Be(5_000m);

        using var draftDoc = JsonDocument.Parse(detail.CurrentDraftJson!);
        draftDoc.RootElement.GetProperty("decision").GetString().Should().Be("Approve");
        draftDoc.RootElement.GetProperty("proposed_amount").GetDecimal().Should().Be(5_000m);
    }

    [Fact]
    public async Task VerifiedExclusion_RemainsSeparateRejectOutcome_EvenWhenCoverageTermsAreMissing()
    {
        var harness = new CarbonWorkspaceHarness();
        var (policy, _, v2) = BuildPolicyWithReadyV1AndIngestedTextOnlyV2();
        harness.Policies.SeedPolicy(policy);
        harness.Policies.SetExclusions(v2.Id, new Exclusion
        {
            Id = Guid.NewGuid(),
            PolicyVersionId = v2.Id,
            PolicyVersion = v2,
            Code = "EX-14",
            Name = "Racing",
            Description = "Any vehicle used in a speed contest, time trial, or racing event is not covered.",
            IsActive = true
        });

        var claim = harness.AddClaim(
            "AUT-2022",
            new DateTime(2026, 4, 1),
            12_000m,
            "Vehicle crashed during an amateur weekend racing speed contest at the track.");

        var runResult = await harness.Orchestrator.RunAsync(claim.Id, "corr-exclusion", CancellationToken.None);

        runResult.PolicyVersion.Should().Be(2);
        runResult.ProposedPayout.Should().Be(0m);
        runResult.AnomalySummary.Should().NotContain(a => a.StartsWith("missing_structured_coverage:"));

        var detail = await harness.QueueReader.GetAsync(runResult.ApprovalItemId!.Value, CancellationToken.None);
        detail!.ProposedAmount.Should().Be(0m);

        using var draftDoc = JsonDocument.Parse(detail.CurrentDraftJson!);
        draftDoc.RootElement.GetProperty("decision").GetString().Should().Be("Reject");
        draftDoc.RootElement.GetProperty("proposed_amount").GetDecimal().Should().Be(0m);

        var decision = await harness.Claims.GetDecisionForRunAsync(runResult.RunId, CancellationToken.None);
        decision!.DecisionType.Should().Be(DecisionType.Reject);
        decision.ApprovedAmount.Should().Be(0m);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-500)]
    public void NonpositiveClaimAmount_RemainsSeparateOutcome_InEngine(decimal nonpositiveAmount)
    {
        var engine = new DeterministicAdjudicationEngine();

        var computation = engine.Compute(new ComputationRequest
        {
            ClaimAmount = nonpositiveAmount,
            IsAdjudicationReady = false
        });

        computation.Sufficient.Should().BeFalse();
        computation.Payable.Should().Be(0m);
        computation.InsufficiencyReason.Should().Be("No claim amount provided.");
        computation.StepTrace.Should().NotContain(s => s.Step == "missing_structured_coverage");
    }

    [Theory]
    [InlineData(4_000, AssigneeRole.Adjuster)]
    [InlineData(15_000, AssigneeRole.Supervisor)]
    [InlineData(45_000, AssigneeRole.Supervisor)]
    [InlineData(150_000, AssigneeRole.Director)]
    public async Task LargeMissingTermsClaim_RoutesUsingOriginalClaimAmount_ToAppropriateReviewer(
        decimal claimAmount,
        AssigneeRole expectedAssignee)
    {
        var harness = new CarbonWorkspaceHarness();
        var (policy, _, _) = BuildPolicyWithReadyV1AndIngestedTextOnlyV2();
        harness.Policies.SeedPolicy(policy);

        var claim = harness.AddClaim("AUT-2022", new DateTime(2026, 5, 1), claimAmount);
        var runResult = await harness.Orchestrator.RunAsync(claim.Id, "corr-routing", CancellationToken.None);

        runResult.ProposedPayout.Should().BeNull();
        var detail = await harness.QueueReader.GetAsync(runResult.ApprovalItemId!.Value, CancellationToken.None);
        detail!.AssignedTo.Should().Be(expectedAssignee);
    }
}
