using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;

namespace ClaimPilot.Domain.Services;

public static class PolicyReadiness
{
    // No product currently declares uncapped pricing. Use the lowest active positive cap.
    public static decimal? ActiveLimit(IEnumerable<CoverageItem> items) =>
        items.Where(c => c.IsActive && c.Type == CoverageType.Limit && c.Amount > 0)
             .Min(c => c.Amount);
}
