using System.Text.Json;
using Microsoft.Extensions.Logging;

using ClaimPilot.Application.Interfaces;
using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;

namespace ClaimPilot.Application.Services;

/// <summary>
/// Implements the approval queue state machine.
///
/// Valid:
///   Pending   → Approved | Rejected | Edited | Escalated
///   Escalated → Edited | Rejected | Escalated | Pending (re-review of complete draft)
///   Edited    → Pending (re-review)
///   Pending   → Pending (re-review / reassign)
///
/// Invalid without supervisor workflow:
///   Approved → Approved | Rejected
///   Rejected → Approved
///
/// Reject and Edit require comments. Every transition is audited.
/// </summary>
public sealed class ApprovalService : IApprovalService
{
    private readonly IApprovalRepository _approvals;
    private readonly IAuditService _audit;
    private readonly IClaimRepository _claims;
    private readonly ILogger<ApprovalService> _logger;

    public ApprovalService(IApprovalRepository approvals, IAuditService audit, IClaimRepository claims, ILogger<ApprovalService> logger)
    {
        _approvals = approvals;
        _audit = audit;
        _claims = claims;
        _logger = logger;
    }

    public Task<ReviewActionResult> ApproveAsync(Guid id, ApproveRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => ApproveCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> ApproveCoreAsync(Guid id, ApproveRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);
        RequireState(item, ApprovalStatus.Pending);

        var decision = await RequireDraftAsync(item, ct);
        EnsureConsistent(item, decision);
        var before = State(item);
        item.Status = ApprovalStatus.Approved;
        item.ReviewedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Approved, req.ReviewerId, req.Comment,
            before, State(item), ct);

        await FinalizeDecisionAsync(item, decision, req.ReviewerId, req.Comment, ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public Task<ReviewActionResult> RejectAsync(Guid id, RejectRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => RejectCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> RejectCoreAsync(Guid id, RejectRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Comment))
            throw new InvalidStateTransitionException("Rejection requires a comment.");

        var item = await GetOrThrowAsync(id, ct);
        RequirePendingOrEscalated(item);

        var before = State(item);
        item.Status = ApprovalStatus.Rejected;
        item.ReviewedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Rejected, req.ReviewerId, req.Comment,
            before, State(item), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public Task<ReviewActionResult> EditAsync(Guid id, EditRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => EditCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> EditCoreAsync(Guid id, EditRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Comment))
            throw new InvalidStateTransitionException("Edit requires a comment.");
        if (string.IsNullOrWhiteSpace(req.EditedDecisionJson))
            throw new InvalidStateTransitionException("Edit requires an edited decision.");

        var item = await GetOrThrowAsync(id, ct);
        RequirePendingOrEscalated(item);

        var edited = ReviewDraft.Parse(req.EditedDecisionJson, req.EditedAmount);
        var decision = await RequireDraftAsync(item, ct);
        var before = State(item);
        var original = item.Summary;
        decision.DecisionType = edited.Type;
        decision.ApprovedAmount = edited.Amount;
        decision.Rationale = req.EditedDecisionJson;
        item.Status = ApprovalStatus.Edited;
        item.ReviewedAt = DateTime.UtcNow;
        item.Summary = req.EditedDecisionJson;

        var diff = ComputeDiff(original, req.EditedDecisionJson);
        await AppendHistoryAsync(item, ApprovalAction.Edited, req.ReviewerId, req.Comment,
            before, State(item), ct, editDiff: diff);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    private async Task<Decision> RequireDraftAsync(ApprovalItem item, CancellationToken ct)
    {
        if (item.RunId is not { } runId ||
            await _claims.GetDecisionForRunAsync(runId, ct) is not { IsFinal: false } decision ||
            decision.AdjudicationRun.ClaimId != item.ClaimId || decision.AdjudicationRun.FinalDecisionId != null)
            throw new InvalidStateTransitionException("A non-final draft for this claim is required.");
        return decision;
    }

    private static void EnsureConsistent(ApprovalItem item, Decision decision)
    {
        if (decision.DecisionType == DecisionType.InsufficientInformation || decision.ApprovedAmount is null)
            throw new InvalidStateTransitionException("Edit the incomplete draft and re-review it before approval.");
        var draft = ReviewDraft.Parse(item.Summary);
        if (decision.DecisionType != draft.Type || decision.ApprovedAmount != draft.Amount)
            throw new InvalidStateTransitionException("The stored decision and review summary disagree.");
    }

    private async Task FinalizeDecisionAsync(ApprovalItem item, Decision decision, string reviewerId,
        string? comment, CancellationToken ct)
    {
        decision.IsFinal = true;
        decision.ApprovalItemId = item.Id;
        var run = decision.AdjudicationRun;
        if (run.FinalDecisionId != decision.Id)
        {
            run.FinalDecisionId = decision.Id;
            run.FinalDecision = decision;
        }
        await _claims.SaveChangesAsync(ct);

        var letterText = BuildLetterText(decision, comment);
        var letter = new DecisionLetter
        {
            DecisionId = decision.Id,
            Decision = decision,
            LetterText = letterText,
            IssuedBy = Guid.TryParse(reviewerId, out var reviewerGuid) ? reviewerGuid : Guid.Empty
        };
        await _claims.AddLetterAsync(letter, ct);

        await _audit.RecordAsync(new AuditLogEntry(
            "Decision", decision.Id, "Finalised",
            ActorId: reviewerId, After: $"Final decision letter issued ({decision.Id}).",
            RunId: run.Id.ToString()), ct);
    }

    private static string BuildLetterText(Decision decision, string? comment)
    {
        var claim = decision.AdjudicationRun?.Claim;
        var @ref = claim is null ? decision.AdjudicationRunId.ToString() : $"{claim.ClaimNumber} ({claim.PolicyNumber})";
        var body = decision.DecisionType == DecisionType.Approve
            ? $"We have approved your claim {claim?.ClaimNumber} under policy {claim?.PolicyNumber}." +
              (decision.ApprovedAmount is { } amt
                  ? $" The approved amount is {amt.ToString("C", System.Globalization.CultureInfo.GetCultureInfo("en-US"))}."
                  : string.Empty)
            : $"We have denied your claim {claim?.ClaimNumber} under policy {claim?.PolicyNumber}. No payout is approved.";
        var note = string.IsNullOrWhiteSpace(comment) ? string.Empty : $" Reviewer note: {comment.Trim()}";
        return $"Re: {(@ref)}\n{body}{note}\nThis is the final decision issued after human review.";
    }

    public Task<ReviewActionResult> ReReviewAsync(Guid id, ReReviewRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => ReReviewCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> ReReviewCoreAsync(Guid id, ReReviewRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);

        if (item.Status is not (ApprovalStatus.Pending or ApprovalStatus.Edited or ApprovalStatus.Escalated))
            throw new InvalidStateTransitionException("A closed decision cannot return to review.");
        EnsureConsistent(item, await RequireDraftAsync(item, ct));
        var before = State(item);
        item.Status = ApprovalStatus.Pending;
        await AppendHistoryAsync(item, ApprovalAction.ReReview, req.ReviewerId, req.Comment,
            before, State(item), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public Task<ReviewActionResult> AssignAsync(Guid id, AssignRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => AssignCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> AssignCoreAsync(Guid id, AssignRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);

        var before = item.AssignedTo;
        item.AssignedTo = req.Assignee;
        item.AssignedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Assigned, req.ActorId, req.Comment,
            before?.ToString(), item.AssignedTo?.ToString(), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public Task<ReviewActionResult> EscalateAsync(Guid id, EscalateRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => EscalateCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> EscalateCoreAsync(Guid id, EscalateRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);

        RequirePendingOrEscalated(item);

        var callerRoles = req.ReviewerRoles ?? Array.Empty<string>();
        var nextAssignee = callerRoles.Any(r => r is "Supervisor" or "Director")
            ? AssigneeRole.Director
            : AssigneeRole.Supervisor;

        var before = item.AssignedTo;
        item.Status = ApprovalStatus.Escalated;
        item.AssignedTo = nextAssignee;
        item.AssignedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Escalated, req.ActorId, req.Comment,
            before?.ToString(), item.AssignedTo?.ToString(), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public Task<ReviewActionResult> OverridePriorityAsync(Guid id, PriorityOverrideRequest req, CancellationToken ct)
        => _approvals.ExecuteReviewAsync(id, () => OverridePriorityCoreAsync(id, req, ct), ct);

    private async Task<ReviewActionResult> OverridePriorityCoreAsync(Guid id, PriorityOverrideRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);

        var before = item.Priority.ToString();
        item.Priority = req.NewPriority;
        item.SLADeadline = DateTime.UtcNow.AddHours(req.NewPriority switch
        {
            Priority.Critical => 4,
            Priority.High => 8,
            _ => 24
        });
        await AppendHistoryAsync(item, ApprovalAction.PriorityOverride, req.ReviewerId, req.Comment,
            before, item.Priority.ToString(), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    private async Task<ApprovalItem> GetOrThrowAsync(Guid id, CancellationToken ct)
    {
        var item = await _approvals.GetAsync(id, ct, includeHistory: false);
        return item ?? throw new InvalidStateTransitionException($"Approval item {id} not found.");
    }

    private static void RequireState(ApprovalItem item, ApprovalStatus expected)
    {
        if (item.Status != expected)
        {
            throw new InvalidStateTransitionException(
                $"Approval item {item.Id} is in state {item.Status}; {expected} required.");
        }
    }

    private static void RequirePendingOrEscalated(ApprovalItem item)
    {
        if (item.Status is not (ApprovalStatus.Pending or ApprovalStatus.Escalated))
        {
            throw new InvalidStateTransitionException(
                $"Approval item {item.Id} is in state {item.Status}; Pending or Escalated required.");
        }
    }

    private static string State(ApprovalItem item) =>
        JsonSerializer.Serialize(new { item.Status, item.AssignedTo, item.Priority, item.Summary });

    private async Task AppendHistoryAsync(
        ApprovalItem item,
        ApprovalAction action,
        string? reviewerId,
        string? comment,
        string? previous,
        string? next,
        CancellationToken ct,
        string? editDiff = null)
    {
        var history = new ApprovalHistory
        {
            ApprovalItemId = item.Id,
            ApprovalItem = item,
            ReviewerId = reviewerId,
            Action = action,
            Comment = comment,
            PreviousState = previous,
            NewState = next,
            EditDiff = editDiff
        };
        await _approvals.AddHistoryAsync(history, ct);

        await _audit.RecordAsync(new AuditLogEntry(
            "ApprovalItem", item.Id, action.ToString(), ActorId: reviewerId,
            Before: previous, After: next, RunId: item.RunId?.ToString()), ct);
    }

    private static string ComputeDiff(string? before, string after)
    {
        if (string.IsNullOrWhiteSpace(before))
            return "+ " + after;

        var beforeLines = (before ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var afterLines = after.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var diff = new List<string>();
        var common = Math.Min(beforeLines.Length, afterLines.Length);
        for (var i = 0; i < common; i++)
        {
            if (beforeLines[i] != afterLines[i])
            {
                diff.Add("- " + beforeLines[i]);
                diff.Add("+ " + afterLines[i]);
            }
        }
        for (var i = common; i < beforeLines.Length; i++) diff.Add("- " + beforeLines[i]);
        for (var i = common; i < afterLines.Length; i++) diff.Add("+ " + afterLines[i]);

        return diff.Count == 0 ? "(no textual change)" : string.Join('\n', diff);
    }
}