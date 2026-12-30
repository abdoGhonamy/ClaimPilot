using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ClaimPilot.API.Controllers;
using ClaimPilot.API.Dtos;
using ClaimPilot.Application.Interfaces.Adjudication;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;

namespace ClaimPilot.Tests.Rev2.Decisions;

public sealed class ReadinessTests
{
    [Fact]
    public void WorkflowRequiresAnActiveValidCapAndDoesNotConfuseExclusionWithMissingTerms()
    {
        var engine = new DeterministicAdjudicationEngine();
        var items = new List<CoverageItem>();
        CoverageItem Term(CoverageType type, decimal? amount, bool active = true) => new()
        {
            PolicyVersion = null!, Code = "test", Name = "test", Amount = amount, Type = type, IsActive = active
        };
        var request = new ComputationRequest { ClaimAmount = 6200 };
        Assert.False(engine.Compute(request).Sufficient);
        foreach (var term in new[] { Term(CoverageType.Deductible, 500), Term(CoverageType.Limit, null),
            Term(CoverageType.Limit, 5000, false), Term(CoverageType.Limit, 0) })
        {
            items.Add(term);
            var cap = PolicyReadiness.ActiveLimit(items);
            var computed = engine.Compute(request with { HasStructuredCoverage = cap.HasValue, Deductible = 500 });
            Assert.False(computed.Sufficient);
            Assert.Equal(0m, computed.Payable);
            Assert.Contains(computed.StepTrace, s => s.Step == "missing_structured_coverage");
        }
        items.Add(Term(CoverageType.Limit, 5000));
        Assert.Equal(5000, engine.Compute(request with { Deductible = 500, CoverageLimit = PolicyReadiness.ActiveLimit(items) }).Payable);
        var excluded = engine.Compute(request with { HasStructuredCoverage = false, ApplicableExclusions = ["FLOOD"] });
        Assert.True(excluded.Sufficient);
        Assert.Equal(0m, excluded.Payable);
        Assert.Contains(excluded.StepTrace, s => s.Step == "exclusion");
        Assert.Equal("No claim amount provided.", engine.Compute(request with { ClaimAmount = 0 }).InsufficiencyReason);
    }

    [Fact]
    public async Task BoundEditAmountCannotExceedRoleEvenWhenOriginalIsSmall()
    {
        var authority = new AuthorityService(Options.Create(new ApprovalAuthorityOptions()));
        using var services = new ServiceCollection().AddSingleton<IAuthorityService>(authority).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, "Adjuster")], "test"));
        var controller = new ReviewController(null!, null!, null!) { ControllerContext = new() { HttpContext = http } };
        var result = await controller.Edit(Guid.NewGuid(), new ReviewEditBody("verify",
            """{"decision":"Approve","proposed_amount":10001}""", null), default);
        Assert.IsType<ForbidResult>(result.Result);
    }
}
