using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;

namespace ClaimPilot.Tests;

public class ApprovalServiceStateMachineTests
{
    private readonly FakeApprovalRepository _repository = new();
    private readonly FakeAuditService _audit = new();
    private readonly ApprovalService _service;
    private readonly Rev2.Decisions.DraftRepository _claims = new();

    public ApprovalServiceStateMachineTests()
    {
        _service = new ApprovalService(_repository, _audit, _claims, NullLogger<ApprovalService>.Instance);
    }

    private ApprovalItem NewPendingItem(Guid? id = null, ApprovalStatus status = ApprovalStatus.Pending)
    {
        var item = new ApprovalItem
        {
            Id = id ?? Guid.NewGuid(),
            ClaimId = Guid.NewGuid(),
            RunId = Guid.NewGuid(),
            Status = status,
            Priority = Priority.Normal,
            Title = "Decision required — CLAIM-2023-001"
        };
        item.Summary = """{"decision":"Approve","proposed_amount":5000}""";
        _claims.Draft = new Decision
        {
            Id = Guid.NewGuid(), DecisionType = DecisionType.Approve, ApprovedAmount = 5000,
            AdjudicationRunId = item.RunId!.Value,
            AdjudicationRun = new AdjudicationRun { Id = item.RunId.Value, ClaimId = item.ClaimId, Claim = null! }
        };
        _repository.AddSeed(item);
        return item;
    }

    [Fact]
    public async Task Pending_CanBeApproved_WithHistoryAndAudit()
    {
        var item = NewPendingItem();
        var reviewer = "supervisor";

        var result = await _service.ApproveAsync(item.Id, new ApproveRequest(reviewer, "looks good"), CancellationToken.None);

        result.NewStatus.Should().Be(ApprovalStatus.Approved);
        item.Status.Should().Be(ApprovalStatus.Approved);
        item.ReviewedAt.Should().NotBeNull();
        item.History.Should().ContainSingle(h => h.Action == ApprovalAction.Approved && h.ReviewerId == reviewer);
        _audit.Entries.Should().ContainSingle(e => e.Action == ApprovalAction.Approved.ToString());
    }

    [Fact]
    public async Task Reject_WithoutComment_Throws()
    {
        var item = NewPendingItem();

        var act = async () => await _service.RejectAsync(item.Id, new RejectRequest("supervisor", string.Empty), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidStateTransitionException>();
        item.Status.Should().Be(ApprovalStatus.Pending);
    }

    [Fact]
    public async Task Reject_WithComment_TransitionsToRejected()
    {
        var item = NewPendingItem();

        var result = await _service.RejectAsync(item.Id, new RejectRequest("supervisor", "not covered"), CancellationToken.None);

        result.NewStatus.Should().Be(ApprovalStatus.Rejected);
        item.Status.Should().Be(ApprovalStatus.Rejected);
    }

    [Fact]
    public async Task AlreadyApproved_CannotBeApprovedAgain()
    {
        var item = NewPendingItem(status: ApprovalStatus.Approved);

        var act = async () => await _service.ApproveAsync(item.Id, new ApproveRequest("supervisor", "again"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidStateTransitionException>();
    }

    [Fact]
    public async Task Edit_RequiresReReview()
    {
        var item = NewPendingItem();

        var result = await _service.EditAsync(item.Id,
            new EditRequest("supervisor", "adjust amount", """{"decision":"Approve","proposed_amount":4000}""", 4000m), CancellationToken.None);

        result.NewStatus.Should().Be(ApprovalStatus.Edited);
        item.Status.Should().Be(ApprovalStatus.Edited);
        item.History.Should().ContainSingle(h => h.Action == ApprovalAction.Edited && h.EditDiff != null);
    }

    [Fact]
    public async Task ReReview_LoopsEditedForward_ToPending()
    {
        var item = NewPendingItem(status: ApprovalStatus.Edited);

        var result = await _service.ReReviewAsync(item.Id, new ReReviewRequest("supervisor", "re-check"), CancellationToken.None);

        result.NewStatus.Should().Be(ApprovalStatus.Pending);
    }

    [Fact]
    public async Task Escalate_ByAdjuster_ForwardsToSupervisor()
    {
        var item = NewPendingItem();

        var result = await _service.EscalateAsync(item.Id,
            new EscalateRequest("adjuster", new[] { "Adjuster" }, "need a supervisor"), CancellationToken.None);

        result.NewStatus.Should().Be(ApprovalStatus.Escalated);
        item.AssignedTo.Should().Be(AssigneeRole.Supervisor);
    }

    [Fact]
    public async Task Escalate_BySupervisor_ForwardsToDirector()
    {
        var item = NewPendingItem();

        var result = await _service.EscalateAsync(item.Id,
            new EscalateRequest("supervisor", new[] { "Supervisor", "Adjuster" }, "need a director"), CancellationToken.None);

        result.NewStatus.Should().Be(ApprovalStatus.Escalated);
        item.AssignedTo.Should().Be(AssigneeRole.Director);
    }

    [Fact]
    public async Task Escalate_NonPendingItem_Throws()
    {
        var item = NewPendingItem(status: ApprovalStatus.Approved);

        var act = async () => await _service.EscalateAsync(item.Id,
            new EscalateRequest("adjuster", new[] { "Adjuster" }, "too late"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidStateTransitionException>();
    }

    [Fact]
    public async Task MissingItem_Throws()
    {
        var act = async () => await _service.ApproveAsync(Guid.NewGuid(), new ApproveRequest("supervisor", null), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidStateTransitionException>();
    }

    [Fact]
    public async Task IncompleteRequiresExplicitEditAndReReviewBeforeIssuingEditedLetter()
    {
        var item = NewPendingItem();
        item.Summary = """{"decision":"InsufficientInformation","proposed_amount":null}""";
        _claims.Draft.DecisionType = DecisionType.InsufficientInformation;
        _claims.Draft.ApprovedAmount = null;
        Task Approve() => _service.ApproveAsync(item.Id, new ApproveRequest("director", null), default);
        Task Review() => _service.ReReviewAsync(item.Id, new ReReviewRequest("director", "verified"), default);
        await Assert.ThrowsAsync<InvalidStateTransitionException>(Approve);
        await Assert.ThrowsAsync<InvalidStateTransitionException>(Review);
        Assert.Empty(item.History);
        Assert.Empty(_claims.Letters);
        Assert.False(_claims.Draft.IsFinal);
        const string json = """{"decision":"Approve","proposed_amount":4200}""";
        await _service.EditAsync(item.Id, new EditRequest("director", "verified", json, 4200), default);
        await Assert.ThrowsAsync<InvalidStateTransitionException>(Approve);
        await Review();
        await Approve();
        Assert.Equal(json, item.Summary);
        Assert.Equal(json, _claims.Draft.Rationale);
        Assert.Equal(4200m, _claims.Draft.ApprovedAmount);
        Assert.Equal(DecisionType.Approve, _claims.Draft.DecisionType);
        Assert.True(_claims.Draft.IsFinal);
        Assert.Equal(3, item.History.Count);
        Assert.Contains("4200", item.History.Last().NewState);
        Assert.Contains("$4,200.00", Assert.Single(_claims.Letters).LetterText);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("""{"decision":"Unknown","proposed_amount":50}""")]
    [InlineData("""{"decision":"Approve","proposed_amount":-1}""")]
    [InlineData("""{"decision":"Reject","proposed_amount":50}""")]
    [InlineData("""{"decision":"Approve","proposed_amount":51}""")]
    [InlineData("""{"decision":"Approve","proposed_amount":1,"proposed_amount":50}""")]
    public async Task InvalidEditsAreSideEffectFree(string json)
    {
        var item = NewPendingItem();
        await Assert.ThrowsAsync<InvalidStateTransitionException>(() =>
            _service.EditAsync(item.Id, new EditRequest("adjuster", "verify", json, 50), default));
        Assert.Equal(ApprovalStatus.Pending, item.Status);
        Assert.Empty(item.History);
        Assert.Equal(5000, _claims.Draft.ApprovedAmount);
    }

    [Fact]
    public async Task EscalatedIncompleteDraft_CanBeEditedReReviewedAndApprovedWithoutDeadlock()
    {
        var item = NewPendingItem();
        item.Summary = """{"decision":"InsufficientInformation","proposed_amount":null}""";
        _claims.Draft.DecisionType = DecisionType.InsufficientInformation;
        _claims.Draft.ApprovedAmount = null;

        var escalated = await _service.EscalateAsync(item.Id,
            new EscalateRequest("adjuster", new[] { "Adjuster" }, "needs supervisor"), default);
        Assert.Equal(ApprovalStatus.Escalated, escalated.NewStatus);
        Assert.Equal(AssigneeRole.Supervisor, item.AssignedTo);

        // Neither direct approval nor re-review shortcut can unlock an incomplete escalated draft.
        await Assert.ThrowsAsync<InvalidStateTransitionException>(() =>
            _service.ApproveAsync(item.Id, new ApproveRequest("supervisor", null), default));
        await Assert.ThrowsAsync<InvalidStateTransitionException>(() =>
            _service.ReReviewAsync(item.Id, new ReReviewRequest("supervisor", "shortcut"), default));

        const string json = """{"decision":"Approve","proposed_amount":4200}""";
        var edited = await _service.EditAsync(item.Id,
            new EditRequest("supervisor", "verified terms", json, 4200m), default);
        Assert.Equal(ApprovalStatus.Edited, edited.NewStatus);

        var returned = await _service.ReReviewAsync(item.Id,
            new ReReviewRequest("supervisor", "ready for final approval"), default);
        Assert.Equal(ApprovalStatus.Pending, returned.NewStatus);

        var approved = await _service.ApproveAsync(item.Id,
            new ApproveRequest("supervisor", "approved after review"), default);
        Assert.Equal(ApprovalStatus.Approved, approved.NewStatus);
        Assert.True(_claims.Draft.IsFinal);
        Assert.Equal(4200m, _claims.Draft.ApprovedAmount);
        Assert.Contains("$4,200.00", Assert.Single(_claims.Letters).LetterText);
    }

    [Fact]
    public async Task EscalatedIncompleteDraft_CanBeRejectedDirectlyWithComment()
    {
        var item = NewPendingItem();
        item.Summary = """{"decision":"InsufficientInformation","proposed_amount":null}""";
        _claims.Draft.DecisionType = DecisionType.InsufficientInformation;
        _claims.Draft.ApprovedAmount = null;

        await _service.EscalateAsync(item.Id,
            new EscalateRequest("adjuster", new[] { "Adjuster" }, "needs supervisor"), default);

        var rejected = await _service.RejectAsync(item.Id,
            new RejectRequest("supervisor", "not covered"), default);
        Assert.Equal(ApprovalStatus.Rejected, rejected.NewStatus);
        Assert.Empty(_claims.Letters);
    }

    [Fact]
    public async Task FinalizedRejectDecision_LetterStatesNoPayoutWithoutApprovedAmountWording()
    {
        var item = NewPendingItem();
        const string json = """{"decision":"Reject","proposed_amount":0}""";
        await _service.EditAsync(item.Id, new EditRequest("supervisor", "excluded peril", json, 0m), default);
        await _service.ReReviewAsync(item.Id, new ReReviewRequest("supervisor", "verified"), default);
        await _service.ApproveAsync(item.Id, new ApproveRequest("supervisor", "confirmed denial"), default);

        var letter = Assert.Single(_claims.Letters).LetterText;
        Assert.Contains("denied your claim", letter);
        Assert.Contains("No payout is approved.", letter);
        Assert.DoesNotContain("approved amount", letter, StringComparison.OrdinalIgnoreCase);
    }
}
