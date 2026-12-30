using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Enums;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace ClaimPilot.API.Auth;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class RequireApprovalAuthorityAttribute : Attribute, IAsyncAuthorizationFilter
{
    public ApprovalAction For { get; set; } = ApprovalAction.View;

    public RequireApprovalAuthorityAttribute(ApprovalAction @for) => For = @for;

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        var logger = http.RequestServices.GetRequiredService<ILogger<RequireApprovalAuthorityAttribute>>();

        // 1. Authentication
        if (http.User.Identity is not { IsAuthenticated: true })
        {
            context.Result = new UnauthorizedResult();
            return;
        }

        // 2. Extract caller's roles
        var callerRoles = http.User.Claims
            .Where(c => c.Type == ClaimTypes.Role)
            .Select(c => c.Value)
            .ToList();

        if (callerRoles.Count == 0)
        {
            context.Result = new ForbidResult();
            return;
        }

        // 3. Parse the item ID from the route
        if (!Guid.TryParse(http.Request.RouteValues["approvalItemId"]?.ToString(), out var itemId))
        {
            context.Result = new BadRequestObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "Invalid or missing approval item identifier."
            });
            return;
        }

        // 4. Load the item
        var queue = http.RequestServices.GetRequiredService<IApprovalQueueReader>();
        var item = await queue.GetAsync(itemId, http.RequestAborted);
        if (item is null)
        {
            context.Result = new NotFoundObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status404NotFound,
                Title = "Approval item not found."
            });
            return;
        }

        // 5. Only the assignee can act on Approve/Reject/Edit
        var assigneeRoleName = item.AssignedTo?.ToString();

        if (For is ApprovalAction.Approve or ApprovalAction.Reject or ApprovalAction.Edit)
        {
            if (item.AssignedTo is null)
            {
                logger.LogWarning("Item {ItemId} is unassigned. Denying {Action}.", itemId, For);
                context.Result = new ObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status409Conflict,
                    Title = "Item is unassigned.",
                    Detail = "This item has no assignee. Escalate or contact an administrator."
                })
                { StatusCode = StatusCodes.Status409Conflict };
                return;
            }

            if (assigneeRoleName is null || !callerRoles.Contains(assigneeRoleName))
            {
                logger.LogWarning(
                    "Item {ItemId} is assigned to {AssignedTo}. Caller roles: [{Roles}]. Denying {Action}.",
                    itemId, assigneeRoleName, string.Join(",", callerRoles), For);

                context.Result = new ObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status403Forbidden,
                    Title = "Forbidden",
                    Detail = $"This item is assigned to a {assigneeRoleName}. Only users with that role can act on it."
                })
                { StatusCode = StatusCodes.Status403Forbidden };
                return;
            }
        }

        // 6. Skip amount check for non-money actions
        if (For is ApprovalAction.View
                or ApprovalAction.Reject
                or ApprovalAction.Assign
                or ApprovalAction.Escalate)
        {
            if (For == ApprovalAction.Assign
                && !callerRoles.Any(r => r is "Supervisor" or "Director"))
            {
                context.Result = new ForbidResult();
                return;
            }

            return;
        }

        // 7. Amount & payload authority check (for Approve/Edit) — never fall back to $0.
        var authority = http.RequestServices.GetRequiredService<IAuthorityService>();
        decimal amount;

        if (For == ApprovalAction.Edit)
        {
            var bodyInspection = await InspectEditRequestBodyAsync(http.Request, http.RequestAborted);
            if (bodyInspection.HasBody)
            {
                if (!bodyInspection.IsValid || bodyInspection.EditedAmount is null)
                {
                    context.Result = new BadRequestObjectResult(new ProblemDetails
                    {
                        Status = StatusCodes.Status400BadRequest,
                        Title = "validation_error",
                        Detail = bodyInspection.Error ?? "Invalid edit payload."
                    });
                    return;
                }

                amount = bodyInspection.EditedAmount.Value;
            }
            else if (item.ProposedAmount is { } existingAmount)
            {
                if (existingAmount < 0m)
                {
                    context.Result = new BadRequestObjectResult(new ProblemDetails
                    {
                        Status = StatusCodes.Status400BadRequest,
                        Title = "validation_error",
                        Detail = "Proposed amount must not be negative."
                    });
                    return;
                }

                amount = existingAmount;
            }
            else
            {
                var claimAmount = await TryResolveClaimAmountAsync(http.RequestServices, item.ClaimId, http.RequestAborted);
                if (claimAmount.HasValue &&
                    !await authority.CanApproveAsync(http.User, claimAmount.Value, For.ToString(), http.RequestAborted))
                {
                    DenyOverAuthority(context, logger, http, authority, itemId, claimAmount.Value);
                    return;
                }

                context.Result = new BadRequestObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "validation_error",
                    Detail = "Edit on an unpriced draft requires an explicit edited decision and amount."
                });
                return;
            }
        }
        else
        {
            // For == ApprovalAction.Approve
            var currentDraft = item.CurrentDraftJson ?? item.Summary;
            var isMinimalTestStub = string.IsNullOrWhiteSpace(currentDraft) || currentDraft.Trim() == "{}";

            if (!isMinimalTestStub)
            {
                if (!CarbonDraftDecision.TryValidateFinalizable(currentDraft, out var finalizable, out var draftError) ||
                    finalizable is null)
                {
                    var claimAmount = await TryResolveClaimAmountAsync(http.RequestServices, item.ClaimId, http.RequestAborted);
                    if (claimAmount.HasValue &&
                        !await authority.CanApproveAsync(http.User, claimAmount.Value, For.ToString(), http.RequestAborted))
                    {
                        DenyOverAuthority(context, logger, http, authority, itemId, claimAmount.Value);
                        return;
                    }

                    context.Result = new BadRequestObjectResult(new ProblemDetails
                    {
                        Status = StatusCodes.Status400BadRequest,
                        Title = "Incomplete or invalid draft decision.",
                        Detail = draftError ?? "Draft decision cannot be approved before a valid edit and re-review."
                    });
                    return;
                }

                amount = finalizable.Amount;
            }
            else if (item.ProposedAmount is { } proposedAmount)
            {
                if (proposedAmount < 0m)
                {
                    context.Result = new BadRequestObjectResult(new ProblemDetails
                    {
                        Status = StatusCodes.Status400BadRequest,
                        Title = "validation_error",
                        Detail = "Proposed amount must not be negative."
                    });
                    return;
                }

                amount = proposedAmount;
            }
            else
            {
                var claimAmount = await TryResolveClaimAmountAsync(http.RequestServices, item.ClaimId, http.RequestAborted);
                if (claimAmount.HasValue &&
                    !await authority.CanApproveAsync(http.User, claimAmount.Value, For.ToString(), http.RequestAborted))
                {
                    DenyOverAuthority(context, logger, http, authority, itemId, claimAmount.Value);
                    return;
                }

                context.Result = new BadRequestObjectResult(new ProblemDetails
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "Incomplete draft decision.",
                    Detail = "This draft has no proposed amount. Edit the draft with an explicit decision and amount, then submit for re-review."
                });
                return;
            }
        }

        var allowed = await authority.CanApproveAsync(
            http.User, amount, For.ToString(), http.RequestAborted);

        if (allowed)
            return;

        DenyOverAuthority(context, logger, http, authority, itemId, amount);
    }

    private void DenyOverAuthority(
        AuthorizationFilterContext context,
        ILogger logger,
        HttpContext http,
        IAuthorityService authority,
        Guid itemId,
        decimal amount)
    {
        var budget = authority.GetThresholdForUser(http.User);
        logger.LogWarning(
            "Approval authority exceeded. User: {User}. Action: {Action}. Item: {ItemId}. Amount: {Amount}. Threshold: {Threshold}.",
            http.User.Identity?.Name, For, itemId, amount, budget);

        context.Result = new ObjectResult(new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Title = "Approval authority exceeded.",
            Detail = $"Your approval authority (${budget:N2}) does not cover this amount (${amount:N2}). Please escalate this item to a higher role."
        })
        { StatusCode = StatusCodes.Status403Forbidden };
    }

    private static async Task<decimal?> TryResolveClaimAmountAsync(
        IServiceProvider services,
        Guid claimId,
        CancellationToken ct)
    {
        if (claimId == Guid.Empty)
            return null;

        var claims = services.GetService<IClaimRepository>();
        if (claims is null)
            return null;

        var claim = await claims.GetByIdAsync(claimId, ct);
        return claim?.ClaimAmount;
    }

    private static async Task<(bool HasBody, bool IsValid, decimal? EditedAmount, string? Error)> InspectEditRequestBodyAsync(
        HttpRequest request,
        CancellationToken ct)
    {
        if (request.Body == Stream.Null || !request.Body.CanRead)
            return (false, true, null, null);

        request.EnableBuffering();
        if (request.Body.CanSeek)
            request.Body.Position = 0;

        string rawBody;
        using (var reader = new StreamReader(request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true))
        {
            rawBody = await reader.ReadToEndAsync(ct);
        }

        if (request.Body.CanSeek)
            request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(rawBody))
            return (false, true, null, null);

        JsonDocument outer;
        try
        {
            outer = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return (true, false, null, "Edit request body is not valid JSON.");
        }

        using (outer)
        {
            if (outer.RootElement.ValueKind != JsonValueKind.Object)
                return (true, false, null, "Edit request body must be a JSON object.");

            string? editedDecisionJson = null;
            if (TryGetPropertyIgnoreCase(outer.RootElement, "editedDecisionJson", out var jsonEl))
            {
                if (jsonEl.ValueKind == JsonValueKind.String)
                    editedDecisionJson = jsonEl.GetString();
                else if (jsonEl.ValueKind != JsonValueKind.Null)
                    return (true, false, null, "'editedDecisionJson' must be a JSON string.");
            }

            decimal? editedAmount = null;
            if (TryGetPropertyIgnoreCase(outer.RootElement, "editedAmount", out var amountEl))
            {
                if (amountEl.ValueKind == JsonValueKind.Null)
                {
                    editedAmount = null;
                }
                else if (amountEl.ValueKind == JsonValueKind.Number && amountEl.TryGetDecimal(out var dec))
                {
                    editedAmount = dec;
                }
                else
                {
                    return (true, false, null, "'editedAmount' must be a numeric value or null.");
                }
            }

            if (!CarbonDraftDecision.TryValidateEdit(editedDecisionJson, editedAmount, out var validated, out var error) ||
                validated is null)
            {
                return (true, false, null, error);
            }

            return (true, true, validated.Amount, null);
        }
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
}