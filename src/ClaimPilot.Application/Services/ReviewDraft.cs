using System.Text.Json;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;

namespace ClaimPilot.Application.Services;

/// <summary>One decision format for the gated write, review commands and authority checks.</summary>
public sealed record ReviewDraft(DecisionType Type, decimal? Amount)
{
    public static ReviewDraft Parse(string? json, decimal? editedAmount = null, bool allowIncomplete = false)
    {
        static InvalidStateTransitionException Invalid() => new(
            "Supply an explicit Approve or Reject decision with a matching nonnegative proposed_amount. A rejection must have zero payout.");
        if (string.IsNullOrWhiteSpace(json)) throw Invalid();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                !root.TryGetProperty("decision", out var value) || value.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("proposed_amount", out var money)) throw Invalid();

            var type = value.GetString() switch
            {
                "Approve" => DecisionType.Approve,
                "Reject" => DecisionType.Reject,
                "InsufficientInformation" when allowIncomplete && money.ValueKind == JsonValueKind.Null
                    => DecisionType.InsufficientInformation,
                _ => throw Invalid()
            };
            if (type == DecisionType.InsufficientInformation) return new(type, null);
            if (money.ValueKind != JsonValueKind.Number || !money.TryGetDecimal(out var amount) || amount < 0 ||
                (type == DecisionType.Reject && amount != 0) || (editedAmount.HasValue && editedAmount != amount))
                throw Invalid();
            return new(type, amount);
        }
        catch (JsonException) { throw Invalid(); }
    }
}
