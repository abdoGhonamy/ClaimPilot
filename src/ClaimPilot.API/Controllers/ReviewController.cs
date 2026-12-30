using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

using System.Security.Claims;

using ClaimPilot.API.Auth;
using ClaimPilot.API.Dtos;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Interfaces.Trace;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;

namespace ClaimPilot.API.Controllers;

[ApiController]
[Route("api/review")]
[Authorize(Roles = "Adjuster,Supervisor,Director")]
public sealed class ReviewController : ControllerBase
{
    private readonly IApprovalQueueReader _queue;
    private readonly IApprovalService _service;
    private readonly ITraceService _trace;
    private readonly IAuthorityService? _authority;

    public ReviewController(
        IApprovalQueueReader queue,
        IApprovalService service,
        ITraceService trace,
        IAuthorityService? authority = null)
    {
        _queue = queue;
        _service = service;
        _trace = trace;
        _authority = authority;
    }

    [HttpGet]
    [ProducesResponseType<IReadOnlyList<ApprovalItemView>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ApprovalItemView>>> Queue(
        [FromQuery] ApprovalStatus? status, [FromQuery] AssigneeRole? assigneeId, [FromQuery] Priority? priority,
        CancellationToken ct)
    {
        var items = await _queue.GetQueueAsync(new ReviewQueueFilter(status ?? ApprovalStatus.Pending, assigneeId, null, priority), ct);
        // A reviewer may only discover work assigned to one of their actual roles.
        // This is enforced server-side, not just hidden by the browser UI.
        return Ok(items.Where(CanView).ToList());
    }

    [HttpGet("{approvalItemId:guid}")]
    [ProducesResponseType<ApprovalItemDetail>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ApprovalItemDetail>> Get(Guid approvalItemId, CancellationToken ct)
    {
        var detail = await _queue.GetAsync(approvalItemId, ct);
        if (detail is null) return NotFound();
        return CanView(detail.AssignedTo) ? Ok(detail) : Forbid();
    }

    [HttpGet("{approvalItemId:guid}/explanation")]
    [ProducesResponseType<ReviewExplanationDto>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReviewExplanationDto>> Explanation(Guid approvalItemId, CancellationToken ct)
    {
        var detail = await _queue.GetAsync(approvalItemId, ct);
        if (detail is null) return NotFound();
        if (!CanView(detail.AssignedTo)) return Forbid();

        var item = (await _queue.GetQueueAsync(new ReviewQueueFilter(null), ct)).FirstOrDefault(x => x.Id == approvalItemId);
        if (item?.RunId is not { } runId) return NotFound();
        var trace = await _trace.GetRunAsync(runId.ToString(), ct);

        var exclusions = trace.Where(row => row.EntityType == "ToolCall" && row.Action == "CheckExclusion")
            .Select(ParseExclusion).Where(row => row is not null).Cast<ReviewExclusionDto>().ToList();

        var anomalies = trace
            .Where(row => (row.EntityType == "ToolCall" && row.Action == "RecordAnomaly") || row.EntityType == "Anomaly")
            .Select(ParseAnomaly)
            .Where(row => row is not null)
            .Cast<ReviewAnomalyDto>()
            .GroupBy(a => $"{a.Type}|{a.Description}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var computation = trace.LastOrDefault(row => row.EntityType == "Computation" && row.Action == "completed");
        var (steps, reason) = ParseComputation(computation?.After);

        if (steps.Any(s => string.Equals(s.Step, "missing_structured_coverage", StringComparison.OrdinalIgnoreCase)) &&
            anomalies.All(a => !string.Equals(a.Type, "missing_structured_coverage", StringComparison.OrdinalIgnoreCase)))
        {
            anomalies.Insert(0, new ReviewAnomalyDto(
                "missing_structured_coverage",
                AnomalySeverity.Warning.ToString(),
                reason ?? "Required structured coverage terms are missing for the applicable policy version; manual review is required.",
                $"run={runId}"));
        }

        return Ok(new ReviewExplanationDto(runId, exclusions, anomalies, steps, reason));
    }

    [HttpPost("{approvalItemId:guid}/approve")]
    [RequireApprovalAuthority(Auth.ApprovalAction.Approve)]
    [ProducesResponseType<ReviewActionResult>(StatusCodes.Status200OK)]
    public async Task<ActionResult<ReviewActionResult>> Approve(Guid approvalItemId, [FromBody] ReviewApproveBody request, CancellationToken ct)
    {
        var authority = ResolveAuthority();
        if (authority is not null && User.Identity is { IsAuthenticated: true })
        {
            var detail = await _queue.GetAsync(approvalItemId, ct);
            if (detail is not null &&
                CarbonDraftDecision.TryValidateFinalizable(detail.CurrentDraftJson ?? detail.Summary, out var finalizable, out _) &&
                finalizable is not null)
            {
                if (!await authority.CanApproveAsync(User, finalizable.Amount, "Approve", ct))
                {
                    var budget = authority.GetThresholdForUser(User);
                    throw new GatedWriteException(
                        $"Your approval authority (${budget:N2}) does not cover this amount (${finalizable.Amount:N2}). Please escalate this item to a higher role.");
                }
            }
        }

        return Ok(await _service.ApproveAsync(approvalItemId, new ApproveRequest(ReviewerId(), request.Comment), ct));
    }

    [HttpPost("{approvalItemId:guid}/reject")]
    [RequireApprovalAuthority(Auth.ApprovalAction.Reject)]
    public async Task<ActionResult<ReviewActionResult>> Reject(Guid approvalItemId, [FromBody] ReviewRejectBody request, CancellationToken ct)
        => Ok(await _service.RejectAsync(approvalItemId, new RejectRequest(ReviewerId(), request.Comment), ct));

    [HttpPost("{approvalItemId:guid}/edit")]
    [RequireApprovalAuthority(Auth.ApprovalAction.Edit)]
    public async Task<ActionResult<ReviewActionResult>> Edit(Guid approvalItemId, [FromBody] ReviewEditBody request, CancellationToken ct)
    {
        if (!CarbonDraftDecision.TryValidateEdit(request.EditedDecisionJson, request.EditedAmount, out var validated, out var error) ||
            validated is null)
        {
            throw new ValidationException(error ?? "Invalid edited decision.");
        }

        var authority = ResolveAuthority();
        if (authority is not null && User.Identity is { IsAuthenticated: true })
        {
            if (!await authority.CanApproveAsync(User, validated.Amount, "Edit", ct))
            {
                var budget = authority.GetThresholdForUser(User);
                throw new GatedWriteException(
                    $"Your approval authority (${budget:N2}) does not cover this amount (${validated.Amount:N2}). Please escalate this item to a higher role.");
            }
        }

        return Ok(await _service.EditAsync(approvalItemId,
            new EditRequest(ReviewerId(), request.Comment, request.EditedDecisionJson, request.EditedAmount), ct));
    }

    [HttpPost("{approvalItemId:guid}/re-review")]
    [Authorize(Roles = "Adjuster,Supervisor,Director")]
    public async Task<ActionResult<ReviewActionResult>> ReReview(Guid approvalItemId, [FromBody] ReviewReReviewBody request, CancellationToken ct)
        => Ok(await _service.ReReviewAsync(approvalItemId, new ReReviewRequest(ReviewerId(), request.Comment), ct));

    [HttpPost("{approvalItemId:guid}/assign")]
    [Authorize(Roles = "Supervisor,Director")]
    public async Task<ActionResult<ReviewActionResult>> Assign(Guid approvalItemId, [FromBody] ReviewAssignBody request, CancellationToken ct)
        => Ok(await _service.AssignAsync(approvalItemId, new AssignRequest(request.Assignee, ReviewerId(), request.Comment), ct));

    [HttpPost("{approvalItemId:guid}/escalate")]
    [Authorize(Roles = "Adjuster,Supervisor,Director")]
    public async Task<ActionResult<ReviewActionResult>> Escalate(Guid approvalItemId, [FromBody] ReviewEscalateBody request, CancellationToken ct)
        => Ok(await _service.EscalateAsync(approvalItemId,
            new EscalateRequest(ReviewerId(), ReviewerRoles(), request.Comment), ct));

    [HttpPost("{approvalItemId:guid}/priority")]
    [Authorize(Roles = "Supervisor,Director")]
    public async Task<ActionResult<ReviewActionResult>> OverridePriority(Guid approvalItemId, [FromBody] ReviewPriorityBody request, CancellationToken ct)
        => Ok(await _service.OverridePriorityAsync(approvalItemId,
            new PriorityOverrideRequest(ReviewerId(), request.NewPriority, request.Comment), ct));

    private IAuthorityService? ResolveAuthority()
        => _authority ?? HttpContext?.RequestServices?.GetService<IAuthorityService>();

    private string ReviewerId() => User.Identity?.Name ?? "anonymous";

    private IReadOnlyList<string> ReviewerRoles()
        => User.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value).ToList();

    private bool CanView(ApprovalItemView item) => CanView(item.AssignedTo);

    private bool CanView(AssigneeRole? assignedTo)
    {
        // Unassigned items are not actionable until routed, so do not expose them
        // through a role-specific work queue.
        return assignedTo.HasValue && User.IsInRole(assignedTo.Value.ToString());
    }

    private static ReviewExclusionDto? ParseExclusion(TraceRecord row)
    {
        try
        {
            using var result = JsonDocument.Parse(row.After ?? "{}");
            return new ReviewExclusionDto(
                result.RootElement.TryGetProperty("Code", out var code) ? code.GetString() ?? "Unknown" : "Unknown",
                result.RootElement.TryGetProperty("Name", out var name) ? name.GetString() : null,
                result.RootElement.TryGetProperty("IsApplicable", out var applies) && applies.GetBoolean(),
                result.RootElement.TryGetProperty("Evidence", out var evidence) ? evidence.GetString() : null);
        }
        catch (JsonException) { return null; }
    }

    private static ReviewAnomalyDto? ParseAnomaly(TraceRecord row)
    {
        try
        {
            using var input = JsonDocument.Parse(row.Before ?? "{}");
            return new ReviewAnomalyDto(
                input.RootElement.TryGetProperty("type", out var type) ? type.GetString() ?? (row.Action ?? "Unknown") : (row.Action ?? "Unknown"),
                input.RootElement.TryGetProperty("severity", out var severity) ? severity.GetString() ?? "Warning" : "Warning",
                input.RootElement.TryGetProperty("description", out var description) ? description.GetString() ?? (row.Message ?? "No description") : (row.Message ?? "No description"),
                input.RootElement.TryGetProperty("evidence", out var evidence) ? evidence.GetString() : null);
        }
        catch (JsonException) { return null; }
    }

    private static (IReadOnlyList<ReviewComputationStepDto> Steps, string? Reason) ParseComputation(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (Array.Empty<ReviewComputationStepDto>(), null);
        try
        {
            using var value = JsonDocument.Parse(json);
            var steps = value.RootElement.TryGetProperty("StepTrace", out var source)
                ? source.EnumerateArray().Select(step => new ReviewComputationStepDto(
                    step.TryGetProperty("Step", out var name) ? name.GetString() ?? "Step" : "Step",
                    step.TryGetProperty("Description", out var description) ? description.GetString() ?? "" : "",
                    step.TryGetProperty("Amount", out var amount) && amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var number) ? number : null,
                    step.TryGetProperty("Detail", out var detail) ? detail.GetString() : null)).ToList()
                : new List<ReviewComputationStepDto>();
            return (steps, value.RootElement.TryGetProperty("InsufficiencyReason", out var reason) ? reason.GetString() : null);
        }
        catch (JsonException) { return (Array.Empty<ReviewComputationStepDto>(), null); }
    }
}
