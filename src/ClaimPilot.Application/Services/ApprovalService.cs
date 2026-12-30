using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

using ClaimPilot.Application.Interfaces;
using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using SecurityClaim = System.Security.Claims.Claim;

namespace ClaimPilot.Application.Services;

/// <summary>
/// Validated representation of a draft decision JSON payload (including initial
/// <see cref="DecisionType.InsufficientInformation"/> drafts).
/// </summary>
public sealed record ParsedDraftDecision(
    DecisionType DecisionType,
    decimal? ProposedAmount,
    string? Rationale,
    string? CitationsJson,
    string NormalizedJson);

/// <summary>
/// Validated representation of an explicit, finalizable human review decision
/// (<see cref="DecisionType.Approve"/> or <see cref="DecisionType.Reject"/> with a
/// concrete non-negative amount).
/// </summary>
public sealed record FinalizableDraftDecision(
    DecisionType DecisionType,
    decimal Amount,
    string? Rationale,
    string? CitationsJson,
    string NormalizedJson);

/// <summary>
/// Shared parser, normalizer, and validator for adjudication draft decision payloads
/// across tool persistence, queue readers, authorization filters, and approval actions.
/// </summary>
public static class CarbonDraftDecision
{
    public static bool TryParseDraft(
        string? json,
        out ParsedDraftDecision? parsed,
        out string? error)
    {
        parsed = null;
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "Draft decision JSON is missing.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            error = "Draft decision JSON is malformed.";
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Draft decision JSON must be a JSON object.";
                return false;
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, "decision", out var decisionElement) ||
                decisionElement.ValueKind != JsonValueKind.String)
            {
                error = "Draft decision JSON is missing a valid string 'decision' property.";
                return false;
            }

            var rawDecision = decisionElement.GetString()?.Trim();
            if (!TryParseDecisionName(rawDecision, out var decisionType))
            {
                error = $"Unknown decision '{rawDecision}'. Expected Approve, Reject, or InsufficientInformation.";
                return false;
            }

            var hasProposedProp = TryGetPropertyIgnoreCase(doc.RootElement, "proposed_amount", out var proposedEl);
            var hasAltAmountProp = TryGetPropertyIgnoreCase(doc.RootElement, "amount", out var altAmountEl);

            decimal? proposedAmount = null;
            if (hasProposedProp)
            {
                if (proposedEl.ValueKind == JsonValueKind.Null)
                {
                    proposedAmount = null;
                }
                else if (proposedEl.ValueKind == JsonValueKind.Number && proposedEl.TryGetDecimal(out var dec))
                {
                    proposedAmount = dec;
                }
                else
                {
                    error = "Draft decision 'proposed_amount' must be a numeric value or null.";
                    return false;
                }
            }

            decimal? altAmount = null;
            if (hasAltAmountProp)
            {
                if (altAmountEl.ValueKind == JsonValueKind.Null)
                {
                    altAmount = null;
                }
                else if (altAmountEl.ValueKind == JsonValueKind.Number && altAmountEl.TryGetDecimal(out var altDec))
                {
                    altAmount = altDec;
                }
                else
                {
                    error = "Draft decision 'amount' must be a numeric value or null.";
                    return false;
                }
            }

            if (proposedAmount.HasValue && altAmount.HasValue && proposedAmount.Value != altAmount.Value)
            {
                error = $"Conflicting amounts in decision JSON: proposed_amount ({proposedAmount.Value}) does not match amount ({altAmount.Value}).";
                return false;
            }

            var effectiveAmount = proposedAmount ?? altAmount;

            if (effectiveAmount is < 0m)
            {
                error = "Proposed amount must not be negative.";
                return false;
            }

            if (decisionType == DecisionType.InsufficientInformation && effectiveAmount.HasValue)
            {
                error = "An InsufficientInformation draft must have a null proposed_amount.";
                return false;
            }

            if (decisionType == DecisionType.Reject && effectiveAmount is > 0m)
            {
                error = "A Reject decision cannot carry a positive proposed amount.";
                return false;
            }

            if (decisionType == DecisionType.Approve && !effectiveAmount.HasValue)
            {
                error = "An Approve decision requires an explicit numeric proposed_amount.";
                return false;
            }

            if (decisionType == DecisionType.Reject && !effectiveAmount.HasValue && !hasProposedProp && !hasAltAmountProp)
            {
                error = "A Reject decision requires an explicit proposed_amount of 0.";
                return false;
            }

            string? rationale = null;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "rationale", out var rationaleEl))
            {
                if (rationaleEl.ValueKind == JsonValueKind.String)
                    rationale = rationaleEl.GetString();
                else if (rationaleEl.ValueKind != JsonValueKind.Null)
                {
                    error = "Draft decision 'rationale' must be a string.";
                    return false;
                }
            }

            string? citationsJson = null;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "citations", out var citationsEl) &&
                citationsEl.ValueKind == JsonValueKind.Array)
            {
                citationsJson = citationsEl.GetRawText();
            }

            var normalizedJson = NormalizeDraftJson(json, decisionType, effectiveAmount);
            parsed = new ParsedDraftDecision(decisionType, effectiveAmount, rationale, citationsJson, normalizedJson);
            return true;
        }
    }

    public static bool TryValidateEdit(
        string? editedDecisionJson,
        decimal? editedAmount,
        out FinalizableDraftDecision? validated,
        out string? error)
    {
        validated = null;
        error = null;

        if (string.IsNullOrWhiteSpace(editedDecisionJson))
        {
            error = "Edit requires an edited decision JSON payload.";
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(editedDecisionJson);
        }
        catch (JsonException)
        {
            error = "Edited decision JSON is malformed.";
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Edited decision JSON must be a JSON object.";
                return false;
            }

            if (!TryGetPropertyIgnoreCase(doc.RootElement, "decision", out var decisionElement) ||
                decisionElement.ValueKind != JsonValueKind.String)
            {
                error = "Edited decision JSON must include an explicit string 'decision' property (Approve or Reject).";
                return false;
            }

            var rawDecision = decisionElement.GetString()?.Trim();
            if (!TryParseDecisionName(rawDecision, out var decisionType))
            {
                error = $"Unknown decision '{rawDecision}'. Expected Approve or Reject.";
                return false;
            }

            if (decisionType == DecisionType.InsufficientInformation)
            {
                error = "Edited decision cannot remain InsufficientInformation. Specify Approve or Reject with an explicit amount.";
                return false;
            }

            decimal? jsonProposed = null;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "proposed_amount", out var proposedEl))
            {
                if (proposedEl.ValueKind == JsonValueKind.Null)
                {
                    jsonProposed = null;
                }
                else if (proposedEl.ValueKind == JsonValueKind.Number && proposedEl.TryGetDecimal(out var dec))
                {
                    jsonProposed = dec;
                }
                else
                {
                    error = "Edited decision 'proposed_amount' must be a numeric value or null.";
                    return false;
                }
            }

            decimal? jsonAlt = null;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "amount", out var altEl))
            {
                if (altEl.ValueKind == JsonValueKind.Null)
                {
                    jsonAlt = null;
                }
                else if (altEl.ValueKind == JsonValueKind.Number && altEl.TryGetDecimal(out var altDec))
                {
                    jsonAlt = altDec;
                }
                else
                {
                    error = "Edited decision 'amount' must be a numeric value or null.";
                    return false;
                }
            }

            if (jsonProposed.HasValue && jsonAlt.HasValue && jsonProposed.Value != jsonAlt.Value)
            {
                error = $"Conflicting amounts in edited JSON: proposed_amount ({jsonProposed.Value}) does not match amount ({jsonAlt.Value}).";
                return false;
            }

            var jsonAmount = jsonProposed ?? jsonAlt;

            if (jsonAmount.HasValue && editedAmount.HasValue && jsonAmount.Value != editedAmount.Value)
            {
                error = $"Conflicting edited amounts: JSON specifies {jsonAmount.Value} while request editedAmount specifies {editedAmount.Value}.";
                return false;
            }

            var effectiveAmount = editedAmount ?? jsonAmount;
            if (!effectiveAmount.HasValue)
            {
                error = "Edited decision requires an explicit proposed amount.";
                return false;
            }

            if (effectiveAmount.Value < 0m)
            {
                error = "Edited amount must not be negative.";
                return false;
            }

            if (decisionType == DecisionType.Reject && effectiveAmount.Value != 0m)
            {
                error = "A Reject decision must have an edited amount of 0.";
                return false;
            }

            string? rationale = null;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "rationale", out var rationaleEl))
            {
                if (rationaleEl.ValueKind == JsonValueKind.String)
                    rationale = rationaleEl.GetString();
                else if (rationaleEl.ValueKind != JsonValueKind.Null)
                {
                    error = "Edited decision 'rationale' must be a string.";
                    return false;
                }
            }

            string? citationsJson = null;
            if (TryGetPropertyIgnoreCase(doc.RootElement, "citations", out var citationsEl) &&
                citationsEl.ValueKind == JsonValueKind.Array)
            {
                citationsJson = citationsEl.GetRawText();
            }

            var normalizedJson = NormalizeDraftJson(editedDecisionJson, decisionType, effectiveAmount.Value);
            validated = new FinalizableDraftDecision(decisionType, effectiveAmount.Value, rationale, citationsJson, normalizedJson);
            return true;
        }
    }

    public static bool TryValidateFinalizable(
        string? json,
        out FinalizableDraftDecision? validated,
        out string? error)
    {
        validated = null;
        if (!TryParseDraft(json, out var parsed, out error) || parsed is null)
            return false;

        if (parsed.DecisionType == DecisionType.InsufficientInformation)
        {
            error = "Cannot approve an insufficient draft. Edit the decision with an explicit outcome and amount, then submit for re-review.";
            return false;
        }

        if (!parsed.ProposedAmount.HasValue)
        {
            error = "Cannot approve a draft without an explicit proposed amount. Edit the decision and submit for re-review.";
            return false;
        }

        if (parsed.ProposedAmount.Value < 0m)
        {
            error = "Proposed amount must not be negative.";
            return false;
        }

        if (parsed.DecisionType == DecisionType.Reject && parsed.ProposedAmount.Value != 0m)
        {
            error = "A Reject decision must have an approved amount of 0.";
            return false;
        }

        validated = new FinalizableDraftDecision(
            parsed.DecisionType,
            parsed.ProposedAmount.Value,
            parsed.Rationale,
            parsed.CitationsJson,
            parsed.NormalizedJson);
        return true;
    }

    public static decimal? TryExtractValidProposedAmount(string? summary)
    {
        if (!TryParseDraft(summary, out var parsed, out _) || parsed is null)
            return null;

        if (parsed.DecisionType == DecisionType.InsufficientInformation)
            return null;

        return parsed.ProposedAmount;
    }

    public static string? ExtractDraftFromHistoryState(string? stateOrDraftJson)
    {
        if (string.IsNullOrWhiteSpace(stateOrDraftJson))
            return null;

        var trimmed = stateOrDraftJson.Trim();
        if (!trimmed.StartsWith('{'))
            return stateOrDraftJson;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Summary", out var summaryEl) &&
                summaryEl.ValueKind == JsonValueKind.String)
            {
                return summaryEl.GetString();
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return trimmed;
    }

    private static bool TryParseDecisionName(string? raw, out DecisionType decisionType)
    {
        if (string.Equals(raw, nameof(DecisionType.Approve), StringComparison.OrdinalIgnoreCase))
        {
            decisionType = DecisionType.Approve;
            return true;
        }

        if (string.Equals(raw, nameof(DecisionType.Reject), StringComparison.OrdinalIgnoreCase))
        {
            decisionType = DecisionType.Reject;
            return true;
        }

        if (string.Equals(raw, nameof(DecisionType.InsufficientInformation), StringComparison.OrdinalIgnoreCase))
        {
            decisionType = DecisionType.InsufficientInformation;
            return true;
        }

        decisionType = default;
        return false;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string NormalizeDraftJson(string originalJson, DecisionType decisionType, decimal? amount)
    {
        var node = JsonNode.Parse(originalJson)?.AsObject() ?? new JsonObject();

        RemoveCaseInsensitive(node, "decision");
        RemoveCaseInsensitive(node, "proposed_amount");
        RemoveCaseInsensitive(node, "amount");

        var rebuilt = new JsonObject
        {
            ["decision"] = decisionType.ToString(),
            ["proposed_amount"] = amount.HasValue ? JsonValue.Create(amount.Value) : null
        };

        foreach (var kv in node)
        {
            rebuilt[kv.Key] = kv.Value?.DeepClone();
        }

        return rebuilt.ToJsonString();
    }

    private static void RemoveCaseInsensitive(JsonObject obj, string key)
    {
        var matches = obj
            .Select(kv => kv.Key)
            .Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var match in matches)
            obj.Remove(match);
    }
}

/// <summary>
/// Implements the approval queue state machine.
///
/// Valid:
///   Pending / Escalated → Approved | Rejected | Edited
///   Edited              → Pending (re-review)
///
/// Invalid:
///   Approved → Approved | Rejected | Edited | ReReview
///   Rejected → Approved | Rejected | Edited | ReReview
///   Edited   → Approved (must re-review first)
///   Pending  → ReReview (must edit before re-review)
///
/// Reject and Edit require comments. Incomplete or malformed drafts can never be
/// approved or unlocked via re-review alone. Every transition is audited.
/// </summary>
public sealed class ApprovalService : IApprovalService
{
    private readonly IApprovalRepository _approvals;
    private readonly IAuditService _audit;
    private readonly IClaimRepository _claims;
    private readonly IAuthorityService? _authority;
    private readonly ILogger<ApprovalService> _logger;

    public ApprovalService(
        IApprovalRepository approvals,
        IAuditService audit,
        IClaimRepository claims,
        ILogger<ApprovalService> logger,
        IAuthorityService? authority = null)
    {
        _approvals = approvals;
        _audit = audit;
        _claims = claims;
        _logger = logger;
        _authority = authority;
    }

    public async Task<ReviewActionResult> ApproveAsync(Guid id, ApproveRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);
        RequireActionableState(item);

        if (!CarbonDraftDecision.TryValidateFinalizable(item.Summary, out var validated, out var error) || validated is null)
            throw new InvalidStateTransitionException(error ?? "Draft decision is invalid or incomplete.");

        if (OriginatedAsIncomplete(item) && !HasCompletedEditAndReReviewCycle(item))
        {
            throw new InvalidStateTransitionException(
                "An originally insufficient draft requires a valid edit followed by re-review before approval.");
        }

        Decision? decision = null;
        if (item.RunId is { } runId && runId != Guid.Empty)
        {
            decision = await _claims.GetDecisionForRunAsync(runId, ct);
            if (decision is not null)
            {
                if (decision.IsFinal)
                    throw new InvalidStateTransitionException("Decision has already been finalized.");

                if (decision.DecisionType == DecisionType.InsufficientInformation)
                {
                    throw new InvalidStateTransitionException(
                        "Cannot approve an unedited InsufficientInformation decision. Edit and re-review first.");
                }
            }
        }

        await EnsureReviewerAuthorityAsync(req.ReviewerId, validated.Amount, "Approve", ct);

        var before = State(item);
        item.Summary = validated.NormalizedJson;
        item.Status = ApprovalStatus.Approved;
        item.ReviewedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Approved, req.ReviewerId, req.Comment,
            before, State(item), ct);

        await FinalizeDecisionAsync(item, validated, decision, req.ReviewerId, req.Comment, ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public async Task<ReviewActionResult> RejectAsync(Guid id, RejectRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Comment))
            throw new InvalidStateTransitionException("Rejection requires a comment.");

        var item = await GetOrThrowAsync(id, ct);
        RequireActionableState(item);

        var before = State(item);
        item.Status = ApprovalStatus.Rejected;
        item.ReviewedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Rejected, req.ReviewerId, req.Comment,
            before, State(item), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public async Task<ReviewActionResult> EditAsync(Guid id, EditRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Comment))
            throw new InvalidStateTransitionException("Edit requires a comment.");
        if (string.IsNullOrWhiteSpace(req.EditedDecisionJson))
            throw new InvalidStateTransitionException("Edit requires an edited decision.");

        var item = await GetOrThrowAsync(id, ct);
        RequireActionableState(item);

        if (!CarbonDraftDecision.TryValidateEdit(req.EditedDecisionJson, req.EditedAmount, out var validated, out var error) ||
            validated is null)
        {
            throw new ValidationException(error ?? "Edited decision is invalid.");
        }

        await EnsureReviewerAuthorityAsync(req.ReviewerId, validated.Amount, "Edit", ct);

        var before = State(item);
        var original = item.Summary;
        item.Status = ApprovalStatus.Edited;
        item.ReviewedAt = DateTime.UtcNow;
        item.Summary = validated.NormalizedJson;

        if (item.RunId is { } runId && runId != Guid.Empty)
        {
            var decision = await _claims.GetDecisionForRunAsync(runId, ct);
            if (decision is not null)
            {
                if (decision.IsFinal)
                    throw new InvalidStateTransitionException("Cannot edit a finalized decision.");

                decision.DecisionType = validated.DecisionType;
                decision.ApprovedAmount = validated.Amount;
                decision.Rationale = validated.NormalizedJson;
                if (validated.CitationsJson is not null)
                    decision.CitationsJson = validated.CitationsJson;
                decision.ApprovalItemId = item.Id;
                await _claims.SaveChangesAsync(ct);
            }
        }

        var diff = ComputeDiff(original, validated.NormalizedJson);
        await AppendHistoryAsync(item, ApprovalAction.Edited, req.ReviewerId, req.Comment,
            before, State(item), ct, editDiff: diff);

        return new ReviewActionResult(item.Id, ApprovalStatus.Pending, item.RunId);
    }

    private async Task FinalizeDecisionAsync(
        ApprovalItem item,
        FinalizableDraftDecision validated,
        Decision? decision,
        string reviewerId,
        string? comment,
        CancellationToken ct)
    {
        decision ??= await _claims.GetDecisionForRunAsync(item.RunId ?? Guid.Empty, ct);
        if (decision is null)
        {
            _logger.LogWarning("Approval {ApprovalId} approved but no draft decision found for run {RunId}", item.Id, item.RunId);
            return;
        }

        decision.DecisionType = validated.DecisionType;
        decision.ApprovedAmount = validated.Amount;
        decision.Rationale = validated.NormalizedJson;
        if (validated.CitationsJson is not null)
            decision.CitationsJson = validated.CitationsJson;
        decision.IsFinal = true;
        decision.ApprovalItemId = item.Id;

        var run = decision.AdjudicationRun;
        if (run is not null && run.FinalDecisionId != decision.Id)
        {
            run.FinalDecisionId = decision.Id;
            run.FinalDecision = decision;
        }
        await _claims.SaveChangesAsync(ct);

        var letterText = BuildLetterText(decision, validated, comment);
        var letter = new DecisionLetter
        {
            Id = Guid.NewGuid(),
            DecisionId = decision.Id,
            Decision = decision,
            LetterText = letterText,
            IssuedBy = Guid.TryParse(reviewerId, out var reviewerGuid) ? reviewerGuid : Guid.Empty
        };
        decision.Letter = letter;
        await _claims.AddLetterAsync(letter, ct);

        await _audit.RecordAsync(new AuditLogEntry(
            "Decision", decision.Id, "Finalised",
            ActorId: reviewerId,
            After: $"Final decision letter issued ({decision.Id}): {validated.DecisionType} {validated.Amount.ToString("F2", CultureInfo.InvariantCulture)}.",
            RunId: run?.Id.ToString() ?? item.RunId?.ToString()), ct);
    }

    private static string BuildLetterText(Decision decision, FinalizableDraftDecision validated, string? comment)
    {
        var claim = decision.AdjudicationRun?.Claim;
        var @ref = claim is null ? decision.AdjudicationRunId.ToString() : $"{claim.ClaimNumber} ({claim.PolicyNumber})";
        var head = validated.DecisionType == DecisionType.Approve
            ? $"We have approved your claim {claim?.ClaimNumber} under policy {claim?.PolicyNumber}."
            : $"We have denied your claim {claim?.ClaimNumber} under policy {claim?.PolicyNumber}.";
        var money = validated.DecisionType == DecisionType.Approve
            ? $" The approved amount is {validated.Amount.ToString("C", CultureInfo.GetCultureInfo("en-US"))}."
            : string.Empty;
        var rationale = string.IsNullOrWhiteSpace(validated.Rationale)
            ? string.Empty
            : $" Basis: {validated.Rationale.Trim()}";
        var note = string.IsNullOrWhiteSpace(comment) ? string.Empty : $" Reviewer note: {comment.Trim()}";
        return $"Re: {(@ref)}\n{head}{money}{rationale}{note}\nThis is the final decision issued after human review.";
    }

    public async Task<ReviewActionResult> ReReviewAsync(Guid id, ReReviewRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);
        RequireState(item, ApprovalStatus.Edited);

        if (!CarbonDraftDecision.TryValidateFinalizable(item.Summary, out _, out var error))
        {
            throw new InvalidStateTransitionException(
                error ?? "Cannot return an incomplete or malformed draft to pending review.");
        }

        if (item.RunId is { } runId && runId != Guid.Empty)
        {
            var decision = await _claims.GetDecisionForRunAsync(runId, ct);
            if (decision is not null && decision.DecisionType == DecisionType.InsufficientInformation)
            {
                throw new InvalidStateTransitionException(
                    "Cannot return an unedited InsufficientInformation decision to pending review.");
            }
        }

        var before = State(item);
        item.Status = ApprovalStatus.Pending;
        await AppendHistoryAsync(item, ApprovalAction.ReReview, req.ReviewerId, req.Comment,
            before, State(item), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public async Task<ReviewActionResult> AssignAsync(Guid id, AssignRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);
        if (item.Status is ApprovalStatus.Approved or ApprovalStatus.Rejected)
            throw new InvalidStateTransitionException($"Approval item {item.Id} is already finalized ({item.Status}).");

        var before = item.AssignedTo;
        item.AssignedTo = req.Assignee;
        item.AssignedAt = DateTime.UtcNow;
        await AppendHistoryAsync(item, ApprovalAction.Assigned, req.ActorId, req.Comment,
            before?.ToString(), item.AssignedTo?.ToString(), ct);

        return new ReviewActionResult(item.Id, item.Status, item.RunId);
    }

    public async Task<ReviewActionResult> EscalateAsync(Guid id, EscalateRequest req, CancellationToken ct)
    {
        var item = await GetOrThrowAsync(id, ct);

        RequireActionableState(item);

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

    public async Task<ReviewActionResult> OverridePriorityAsync(Guid id, PriorityOverrideRequest req, CancellationToken ct)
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
        var item = await _approvals.GetAsync(id, ct, includeHistory: true);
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

    private static void RequireActionableState(ApprovalItem item)
    {
        if (item.Status is not (ApprovalStatus.Pending or ApprovalStatus.Escalated))
        {
            throw new InvalidStateTransitionException(
                $"Approval item {item.Id} is in state {item.Status}; {ApprovalStatus.Pending} required.");
        }
    }

    private static bool OriginatedAsIncomplete(ApprovalItem item)
    {
        var created = item.History
            .OrderBy(h => h.CreatedAt)
            .FirstOrDefault(h => h.Action == ApprovalAction.Created);
        if (created is not null)
        {
            var initialDraft = CarbonDraftDecision.ExtractDraftFromHistoryState(created.NewState);
            return !CarbonDraftDecision.TryValidateFinalizable(initialDraft, out _, out _);
        }

        var earliest = item.History
            .OrderBy(h => h.CreatedAt)
            .FirstOrDefault(h => !string.IsNullOrWhiteSpace(h.PreviousState));
        if (earliest is not null)
        {
            var initialDraft = CarbonDraftDecision.ExtractDraftFromHistoryState(earliest.PreviousState);
            return !CarbonDraftDecision.TryValidateFinalizable(initialDraft, out _, out _);
        }

        return false;
    }

    private static bool HasCompletedEditAndReReviewCycle(ApprovalItem item)
    {
        var history = item.History.ToList();
        var lastEditIndex = history.FindLastIndex(h => h.Action == ApprovalAction.Edited);
        var lastReReviewIndex = history.FindLastIndex(h => h.Action == ApprovalAction.ReReview);
        return lastEditIndex >= 0 && lastReReviewIndex > lastEditIndex;
    }

    private async Task EnsureReviewerAuthorityAsync(
        string? reviewerId,
        decimal amount,
        string action,
        CancellationToken ct)
    {
        if (_authority is null)
            return;

        if (!TryBuildPrincipalFromReviewerId(reviewerId, out var principal))
            return;

        var allowed = await _authority.CanApproveAsync(principal, amount, action, ct);
        if (!allowed)
        {
            var threshold = _authority.GetThresholdForUser(principal);
            throw new GatedWriteException(
                $"Your approval authority (${threshold:N2}) does not cover this amount (${amount:N2}). Please escalate this item to a higher role.");
        }
    }

    private static bool TryBuildPrincipalFromReviewerId(string? reviewerId, out ClaimsPrincipal principal)
    {
        principal = null!;
        if (string.IsNullOrWhiteSpace(reviewerId))
            return false;

        var normalized = reviewerId.Trim();
        string[]? roles = null;

        if (normalized.Equals("director", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("director-", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("director_", StringComparison.OrdinalIgnoreCase))
        {
            roles = new[] { "Director", "Supervisor", "Adjuster" };
        }
        else if (normalized.Equals("supervisor", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("supervisor-", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("supervisor_", StringComparison.OrdinalIgnoreCase))
        {
            roles = new[] { "Supervisor", "Adjuster" };
        }
        else if (normalized.Equals("adjuster", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("adjuster-", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("adjuster_", StringComparison.OrdinalIgnoreCase))
        {
            roles = new[] { "Adjuster" };
        }
        else if (normalized.Equals("viewer", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("viewer-", StringComparison.OrdinalIgnoreCase) ||
                 normalized.StartsWith("viewer_", StringComparison.OrdinalIgnoreCase))
        {
            roles = new[] { "Viewer" };
        }

        if (roles is null)
            return false;

        var identity = new ClaimsIdentity("ApprovalService");
        identity.AddClaim(new SecurityClaim(ClaimTypes.Name, normalized));
        foreach (var role in roles)
            identity.AddClaim(new SecurityClaim(ClaimTypes.Role, role));

        principal = new ClaimsPrincipal(identity);
        return true;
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