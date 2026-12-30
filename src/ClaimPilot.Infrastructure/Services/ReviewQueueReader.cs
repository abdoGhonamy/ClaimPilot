using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Interfaces.Trace;
using ClaimPilot.Domain.Enums;

namespace ClaimPilot.Infrastructure.Services;

/// <summary>Reads the review queue surfaces for adjusters/supervisors.</summary>
public sealed class ReviewQueueReader : IApprovalQueueReader
{
    private readonly IApprovalRepository _approvals;
    private readonly IClaimRepository _claims;

    public ReviewQueueReader(IApprovalRepository approvals, IClaimRepository claims)
    {
        _approvals = approvals;
        _claims = claims;
    }

    public async Task<IReadOnlyList<ApprovalItemView>> GetQueueAsync(ReviewQueueFilter filter, CancellationToken ct)
    {
        var items = await _approvals.QueryAsync(filter.Status, filter.AssigneeId, filter.Priority, ct);
        var views = new List<ApprovalItemView>();
        foreach (var item in items)
        {
            var claim = await _claims.GetByIdAsync(item.ClaimId, ct);
            var now = DateTime.UtcNow;
            views.Add(new ApprovalItemView(
                item.Id,
                item.Title,
                item.Summary,
                claim?.ClaimNumber ?? string.Empty,
                item.Status,
                item.Priority,
                item.SLADeadline,
                item.AssignedTo,
                IsLate: item.SLADeadline.HasValue && item.Status == ApprovalStatus.Pending && now > item.SLADeadline,
                item.CreatedAt,
                item.ReviewedAt,
                item.RunId));
        }
        return views;
    }

    public async Task<ApprovalItemDetail?> GetAsync(Guid approvalItemId, CancellationToken ct)
    {
        var item = await _approvals.GetAsync(approvalItemId, ct, includeHistory: true);
        if (item is null) return null;

        var claim = await _claims.GetByIdAsync(item.ClaimId, ct);

        var orderedHistory = item.History.OrderBy(h => h.CreatedAt).ToList();
        var createdDraft = orderedHistory
            .FirstOrDefault(h => h.Action == ApprovalAction.Created)?.NewState;
        var firstEditPrevious = orderedHistory
            .FirstOrDefault(h => h.Action == ApprovalAction.Edited)?.PreviousState;
        var lastEditState = orderedHistory
            .LastOrDefault(h => h.Action == ApprovalAction.Edited)?.NewState;

        var originalDraftJson = Application.Services.CarbonDraftDecision.ExtractDraftFromHistoryState(createdDraft)
            ?? Application.Services.CarbonDraftDecision.ExtractDraftFromHistoryState(firstEditPrevious)
            ?? item.Summary;

        var editedDraftJson = Application.Services.CarbonDraftDecision.ExtractDraftFromHistoryState(lastEditState)
            ?? string.Empty;

        // The draft summary carries the JSON draft (original and any edits kept in history).
        return new ApprovalItemDetail(
            item.Id,
            item.Title,
            item.Summary,
            item.ClaimId,
            claim?.ClaimNumber ?? string.Empty,
            item.Status,
            item.Priority,
            item.SLADeadline,
            item.AssignedTo,
            OriginalDraftJson: originalDraftJson,
            CurrentDraftJson: item.Summary,
            EditedDraftJson: editedDraftJson,
            ProposedAmount: Application.Services.CarbonDraftDecision.TryExtractValidProposedAmount(item.Summary),
            item.CreatedAt,
            item.ReviewedAt,
            orderedHistory.Select(h => new ApprovalHistoryView(
                h.Id, h.Action, h.ReviewerId, h.Comment, h.PreviousState, h.NewState, h.EditDiff, h.CreatedAt)).ToList());
    }
}