using System.Text.Json;

using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

using ClaimPilot.API.Dtos;
using ClaimPilot.Application.Interfaces.Orchestration;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using AuthApprovalAction = ClaimPilot.API.Auth.ApprovalAction;

namespace ClaimPilot.Tests.Rev2.Decisions;

public sealed class HumanApprovalLifecycleAcceptanceTests
{
    private static async Task<(CarbonWorkspaceHarness Harness, RunResult Run, Guid ApprovalItemId)> CreateInsufficientRunAsync(
        decimal claimAmount = 8_000m)
    {
        var harness = new CarbonWorkspaceHarness();
        var policy = new Policy
        {
            Id = Guid.NewGuid(),
            PolicyNumber = "HOM-INGESTED-2026",
            ProductLine = "HOME",
            Name = "Ingested Home Policy",
            Status = PolicyStatus.Active
        };
        var version = new PolicyVersion
        {
            Id = Guid.NewGuid(),
            PolicyId = policy.Id,
            Policy = policy,
            Version = 1,
            EffectiveDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Status = PolicyVersionStatus.Active
        };
        version.Chunks.Add(new PolicyChunk
        {
            Id = Guid.NewGuid(),
            PolicyVersionId = version.Id,
            PolicyVersion = version,
            Section = "Covered Perils",
            Clause = "2.1",
            Page = 3,
            Content = "Sudden and accidental fire damage to dwelling is covered subject to schedule limits.",
            ContentHash = Guid.NewGuid().ToString("N")
        });
        policy.Versions.Add(version);
        harness.Policies.SeedPolicy(policy);

        var claim = harness.AddClaim(
            "HOM-INGESTED-2026",
            new DateTime(2026, 6, 15),
            claimAmount,
            "Kitchen fire damaged cabinets and drywall; contractor repair estimate attached.");

        var run = await harness.Orchestrator.RunAsync(claim.Id, "corr-lifecycle", CancellationToken.None);
        return (harness, run, run.ApprovalItemId!.Value);
    }

    [Fact]
    public async Task DirectApproval_OfInsufficientDraft_FailsWithoutMutatingStateOrIssuingLetter()
    {
        var (harness, run, itemId) = await CreateInsufficientRunAsync(claimAmount: 8_000m);

        // 1. Authorization filter blocks direct approve on null-proposal insufficient draft (no $0 fallback):
        var filterCtx = await harness.RunAuthorityFilterAsync(
            CarbonWorkspaceHarness.BuildPrincipal("adjuster", "Adjuster"),
            itemId,
            AuthApprovalAction.Approve);
        filterCtx.Result.Should().BeOfType<BadRequestObjectResult>();

        // 2. ApprovalService blocks direct approve before status change, history write, or letter generation:
        var auditCountBefore = harness.Audit.Entries.Count;
        var itemBefore = await harness.Approvals.GetAsync(itemId, CancellationToken.None, includeHistory: true);
        var historyCountBefore = itemBefore!.History.Count;

        var act = () => harness.ApprovalService.ApproveAsync(
            itemId,
            new ApproveRequest("adjuster", "attempt direct approve"),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidStateTransitionException>();

        var itemAfter = await harness.Approvals.GetAsync(itemId, CancellationToken.None, includeHistory: true);
        itemAfter!.Status.Should().Be(ApprovalStatus.Pending);
        itemAfter.ReviewedAt.Should().BeNull();
        itemAfter.History.Should().HaveCount(historyCountBefore);
        harness.Audit.Entries.Should().HaveCount(auditCountBefore);

        var decision = await harness.Claims.GetDecisionForRunAsync(run.RunId, CancellationToken.None);
        decision!.IsFinal.Should().BeFalse();
        decision.DecisionType.Should().Be(DecisionType.InsufficientInformation);
        harness.Claims.Letters.Should().BeEmpty();
    }

    [Fact]
    public async Task ReReviewShortcut_NeverUnlocksIncompleteDraft()
    {
        var (harness, run, itemId) = await CreateInsufficientRunAsync(claimAmount: 8_000m);
        var item = (await harness.Approvals.GetAsync(itemId, CancellationToken.None, includeHistory: true))!;
        var historyCountBefore = item.History.Count;

        // Shortcut 1: calling ReReview directly on Pending insufficient item fails before mutating status or history:
        var directReReview = () => harness.ApprovalService.ReReviewAsync(
            itemId,
            new ReReviewRequest("adjuster", "try shortcut"),
            CancellationToken.None);
        await directReReview.Should().ThrowAsync<InvalidStateTransitionException>();
        item.Status.Should().Be(ApprovalStatus.Pending);
        item.History.Should().HaveCount(historyCountBefore);

        // Shortcut 2: even if item status were forced to Edited without a valid complete draft, ReReview & Approve still fail:
        item.Status = ApprovalStatus.Edited;
        var forcedReReview = () => harness.ApprovalService.ReReviewAsync(
            itemId,
            new ReReviewRequest("adjuster", "forced edited shortcut"),
            CancellationToken.None);
        await forcedReReview.Should().ThrowAsync<InvalidStateTransitionException>();

        item.Status = ApprovalStatus.Pending;
        var subsequentApprove = () => harness.ApprovalService.ApproveAsync(
            itemId,
            new ApproveRequest("adjuster", "approve after shortcut"),
            CancellationToken.None);
        await subsequentApprove.Should().ThrowAsync<InvalidStateTransitionException>();

        var decision = await harness.Claims.GetDecisionForRunAsync(run.RunId, CancellationToken.None);
        decision!.IsFinal.Should().BeFalse();
        harness.Claims.Letters.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidEdit_AndReReview_SynchronizeDecisionSummaryHistoryAndFinalLetter()
    {
        var (harness, run, itemId) = await CreateInsufficientRunAsync(claimAmount: 18_000m);

        // $18,000 claim with null proposal was routed to Supervisor:
        var initialDetail = await harness.QueueReader.GetAsync(itemId, CancellationToken.None);
        initialDetail!.AssignedTo.Should().Be(AssigneeRole.Supervisor);
        initialDetail.ProposedAmount.Should().BeNull();

        var editedJson = JsonSerializer.Serialize(new
        {
            decision = "Approve",
            proposed_amount = 16_500m,
            rationale = "Verified dwelling fire schedule manually: $18,000 loss minus $1,500 deductible."
        });

        // Step 1: Supervisor edits draft with explicit decision and amount
        var controller = harness.BuildReviewController("supervisor", "Supervisor", "Adjuster");
        var editResponse = await controller.Edit(
            itemId,
            new ReviewEditBody("Manual policy schedule verification complete.", editedJson, 16_500m),
            CancellationToken.None);
        editResponse.Result.Should().BeOfType<OkObjectResult>();

        // Cannot approve directly while still in Edited state before ReReview:
        var approveBeforeReReview = () => harness.ApprovalService.ApproveAsync(
            itemId,
            new ApproveRequest("supervisor", "skipping re-review"),
            CancellationToken.None);
        await approveBeforeReReview.Should().ThrowAsync<InvalidStateTransitionException>();
        harness.Claims.Letters.Should().BeEmpty();

        // Step 2: Return to pending via ReReview
        var reReviewResponse = await controller.ReReview(
            itemId,
            new ReviewReReviewBody("Ready for final approval."),
            CancellationToken.None);
        reReviewResponse.Result.Should().BeOfType<OkObjectResult>();

        var pendingDetail = await harness.QueueReader.GetAsync(itemId, CancellationToken.None);
        pendingDetail!.Status.Should().Be(ApprovalStatus.Pending);
        pendingDetail.ProposedAmount.Should().Be(16_500m);
        pendingDetail.OriginalDraftJson.Should().Contain("InsufficientInformation");
        pendingDetail.EditedDraftJson.Should().Contain("16500");

        // Step 3: Approve finalized decision
        var approveFilter = await harness.RunAuthorityFilterAsync(
            CarbonWorkspaceHarness.BuildPrincipal("supervisor", "Supervisor", "Adjuster"),
            itemId,
            AuthApprovalAction.Approve);
        approveFilter.Result.Should().BeNull();

        var approveResponse = await controller.Approve(
            itemId,
            new ReviewApproveBody("Approved after manual coverage verification."),
            CancellationToken.None);
        approveResponse.Result.Should().BeOfType<OkObjectResult>();

        // Verify full synchronization across ApprovalItem, History, Decision, AdjudicationRun, and DecisionLetter:
        var finalDetail = await harness.QueueReader.GetAsync(itemId, CancellationToken.None);
        finalDetail!.Status.Should().Be(ApprovalStatus.Approved);
        finalDetail.ProposedAmount.Should().Be(16_500m);
        finalDetail.History.Select(h => h.Action).Should().ContainInOrder(
            ApprovalAction.Created,
            ApprovalAction.Edited,
            ApprovalAction.ReReview,
            ApprovalAction.Approved);

        var decision = await harness.Claims.GetDecisionForRunAsync(run.RunId, CancellationToken.None);
        decision.Should().NotBeNull();
        decision!.IsFinal.Should().BeTrue();
        decision.DecisionType.Should().Be(DecisionType.Approve);
        decision.ApprovedAmount.Should().Be(16_500m);
        decision.ApprovalItemId.Should().Be(itemId);
        decision.Rationale.Should().Contain("\"decision\":\"Approve\"").And.Contain("16500");

        var adjudicationRun = await harness.Claims.GetRunAsync(run.RunId, CancellationToken.None);
        adjudicationRun!.FinalDecisionId.Should().Be(decision.Id);

        var letter = harness.Claims.Letters.Should().ContainSingle().Subject;
        letter.DecisionId.Should().Be(decision.Id);
        letter.LetterText.Should().Contain("approved");
        letter.LetterText.Should().Contain("$16,500.00");
        letter.LetterText.Should().Contain("Approved after manual coverage verification.");
    }

    [Fact]
    public async Task OverAuthorityEdit_FailsAtFilterControllerAndService_WithoutMutatingDraft()
    {
        var (harness, run, itemId) = await CreateInsufficientRunAsync(claimAmount: 8_000m);

        // Item is assigned to Adjuster ($8,000 <= $10,000), but Adjuster attempts to edit payout to $25,000:
        var overAuthorityJson = JsonSerializer.Serialize(new
        {
            decision = "Approve",
            proposed_amount = 25_000m,
            rationale = "Attempting payout above adjuster limit."
        });

        // 1. Filter level returns 403 Forbidden:
        var filterCtx = await harness.RunAuthorityFilterAsync(
            CarbonWorkspaceHarness.BuildPrincipal("adjuster", "Adjuster"),
            itemId,
            AuthApprovalAction.Edit,
            new { comment = "raise payout", editedDecisionJson = overAuthorityJson, editedAmount = 25_000m });

        var filterResult = filterCtx.Result.Should().BeOfType<ObjectResult>().Subject;
        filterResult.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        // 2. Controller level throws GatedWriteException (403):
        var controller = harness.BuildReviewController("adjuster", "Adjuster");
        var controllerAct = () => controller.Edit(
            itemId,
            new ReviewEditBody("raise payout", overAuthorityJson, 25_000m),
            CancellationToken.None);
        await controllerAct.Should().ThrowAsync<GatedWriteException>();

        // 3. Service level throws GatedWriteException (403) before any mutation:
        var serviceAct = () => harness.ApprovalService.EditAsync(
            itemId,
            new EditRequest("adjuster", "raise payout", overAuthorityJson, 25_000m),
            CancellationToken.None);
        await serviceAct.Should().ThrowAsync<GatedWriteException>();

        var item = await harness.Approvals.GetAsync(itemId, CancellationToken.None, includeHistory: true);
        item!.Status.Should().Be(ApprovalStatus.Pending);
        item.History.Should().NotContain(h => h.Action == ApprovalAction.Edited);

        var decision = await harness.Claims.GetDecisionForRunAsync(run.RunId, CancellationToken.None);
        decision!.DecisionType.Should().Be(DecisionType.InsufficientInformation);
        decision.ApprovedAmount.Should().BeNull();
    }

    [Theory]
    [InlineData("{not-valid-json", 4000)]
    [InlineData("{\"proposed_amount\":4000}", 4000)]
    [InlineData("{\"decision\":\"UnknownOutcome\",\"proposed_amount\":4000}", 4000)]
    [InlineData("{\"decision\":\"99\",\"proposed_amount\":4000}", 4000)]
    [InlineData("{\"decision\":\"InsufficientInformation\",\"proposed_amount\":null}", null)]
    [InlineData("{\"decision\":\"Approve\",\"proposed_amount\":null}", null)]
    [InlineData("{\"decision\":\"Approve\",\"proposed_amount\":3000}", 4500)]
    [InlineData("{\"decision\":\"Approve\",\"proposed_amount\":-100}", -100)]
    [InlineData("{\"decision\":\"Reject\",\"proposed_amount\":500}", 500)]
    public async Task MalformedUnknownOrConflictingEdits_AreRejectedBeforeMutatingState(
        string invalidJson,
        int? editedAmount)
    {
        var (harness, run, itemId) = await CreateInsufficientRunAsync(claimAmount: 5_000m);
        decimal? amountDecimal = editedAmount.HasValue ? editedAmount.Value : null;

        var act = () => harness.ApprovalService.EditAsync(
            itemId,
            new EditRequest("adjuster", "attempt invalid edit", invalidJson, amountDecimal),
            CancellationToken.None);

        await act.Should().ThrowAsync<DomainException>();

        var item = await harness.Approvals.GetAsync(itemId, CancellationToken.None, includeHistory: true);
        item!.Status.Should().Be(ApprovalStatus.Pending);
        item.History.Should().NotContain(h => h.Action == ApprovalAction.Edited);

        var decision = await harness.Claims.GetDecisionForRunAsync(run.RunId, CancellationToken.None);
        decision!.DecisionType.Should().Be(DecisionType.InsufficientInformation);
    }

    [Theory]
    [InlineData("{malformed")]
    [InlineData("{\"decision\":\"Unknown\",\"proposed_amount\":1000}")]
    [InlineData("{\"decision\":\"Approve\",\"proposed_amount\":null}")]
    public async Task MalformedOrUnknownInitialDraft_CannotBeApprovedEvenIfSeededDirectly(string badSummary)
    {
        var harness = new CarbonWorkspaceHarness();
        var item = new ApprovalItem
        {
            Id = Guid.NewGuid(),
            ClaimId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            Status = ApprovalStatus.Pending,
            Priority = Priority.Normal,
            AssignedTo = AssigneeRole.Supervisor,
            Summary = badSummary
        };
        harness.Approvals.AddSeed(item);

        var act = () => harness.ApprovalService.ApproveAsync(
            item.Id,
            new ApproveRequest("supervisor", "should fail"),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidStateTransitionException>();
        item.Status.Should().Be(ApprovalStatus.Pending);
        item.History.Should().BeEmpty();
        harness.Claims.Letters.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{not-json")]
    [InlineData("{\"decision\":\"Maybe\",\"proposed_amount\":1000}")]
    [InlineData("{\"proposed_amount\":1000}")]
    [InlineData("{\"decision\":\"InsufficientInformation\",\"proposed_amount\":500}")]
    public async Task ToolRegistryService_DraftAdjudication_RejectsMalformedOrUnknownDecisionPayloads(string invalidDraft)
    {
        var harness = new CarbonWorkspaceHarness();
        var claim = harness.AddClaim("AUT-2022", new DateTime(2026, 2, 1), 3_000m);
        var run = await harness.Claims.CreateRunAsync(claim.Id, CancellationToken.None);

        var registry = new ClaimPilot.Infrastructure.Services.ToolRegistryService(
            harness.Policies,
            harness.Claims,
            harness.Audit,
            new ClaimPilot.Infrastructure.Services.ToolTraceWriter(harness.Trace),
            db: null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ClaimPilot.Infrastructure.Services.ToolRegistryService>.Instance);

        var record = await registry.ExecuteAsync(
            ToolName.DraftAdjudication,
            AgentType.AdjudicationDrafter,
            new Dictionary<string, string> { ["decision_json"] = invalidDraft },
            run.Id,
            "corr-bad-tool-draft",
            CancellationToken.None);

        record.Succeeded.Should().BeFalse();
        harness.Audit.Entries.Should().NotContain(e => e.Action == "DraftCreated");
    }

    [Fact]
    public async Task AuthorityFilter_WhenProposalIsNull_ChecksClaimAmount_AndDeniesOverAuthorityWith403()
    {
        var harness = new CarbonWorkspaceHarness();
        var claim = harness.AddClaim("AUT-2022", new DateTime(2026, 2, 1), 25_000m);
        var item = new ApprovalItem
        {
            Id = Guid.NewGuid(),
            ClaimId = claim.Id,
            RunId = Guid.NewGuid(),
            Status = ApprovalStatus.Pending,
            Priority = Priority.Normal,
            AssignedTo = AssigneeRole.Adjuster,
            Summary = "{\"decision\":\"InsufficientInformation\",\"proposed_amount\":null}"
        };
        harness.Approvals.AddSeed(item);

        var filterCtx = await harness.RunAuthorityFilterAsync(
            CarbonWorkspaceHarness.BuildPrincipal("adjuster", "Adjuster"),
            item.Id,
            AuthApprovalAction.Approve);

        var denied = filterCtx.Result.Should().BeOfType<ObjectResult>().Subject;
        denied.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }
}
