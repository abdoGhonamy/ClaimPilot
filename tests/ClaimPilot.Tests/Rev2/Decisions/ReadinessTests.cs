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
            Code = "test", Name = "test", Amount = amount, Type = type, IsActive = active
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
        var forbidden = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(forbidden.Value);
        Assert.Contains("escalate", problem.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PolicyReadinessAndEngineRejectMalformedDeductibleAndCoinsuranceTerms()
    {
        var engine = new DeterministicAdjudicationEngine();
        static CoverageItem Limit(decimal? amount) => new()
        {
            Code = "LIM", Name = "Limit", Type = CoverageType.Limit, Amount = amount, IsActive = true
        };
        static CoverageItem Deductible(decimal? amount) => new()
        {
            Code = "DED", Name = "Deductible", Type = CoverageType.Deductible, Amount = amount, IsActive = true
        };
        static CoverageItem Coinsurance(decimal? rate) => new()
        {
            Code = "COIN", Name = "Coinsurance", Type = CoverageType.Coinsurance, PercentageRate = rate, IsActive = true
        };

        foreach (var bad in new[]
        {
            new[] { Limit(5000m), Deductible(-100m) },
            new[] { Limit(5000m), Deductible(null) },
            new[] { Limit(5000m), Coinsurance(0m) },
            new[] { Limit(5000m), Coinsurance(1.25m) },
            new[] { Limit(5000m), Coinsurance(null) }
        })
        {
            var assessed = PolicyReadiness.Evaluate(bad, sectionCount: 1);
            Assert.True(assessed.IsSearchable);
            Assert.False(assessed.IsAdjudicationReady);
        }

        var uncapped = PolicyReadiness.Evaluate([Deductible(500m)], sectionCount: 2, allowsUncappedCoverage: true);
        Assert.True(uncapped.IsSearchable);
        Assert.True(uncapped.IsAdjudicationReady);

        foreach (var badReq in new[]
        {
            new ComputationRequest { ClaimAmount = 1000m, Deductible = -50m, CoverageLimit = 5000m },
            new ComputationRequest { ClaimAmount = 1000m, CoinsuranceRate = 1.5m, CoverageLimit = 5000m },
            new ComputationRequest { ClaimAmount = 1000m, CoinsuranceRate = 0m, CoverageLimit = 5000m },
            new ComputationRequest { ClaimAmount = 1000m, CoverageLimit = 0m }
        })
        {
            var computed = engine.Compute(badReq);
            Assert.False(computed.Sufficient);
            Assert.Equal(0m, computed.Payable);
            Assert.Contains(computed.StepTrace, s => s.Step == "missing_structured_coverage");
        }
    }

    [Fact]
    public async Task DocumentsControllerPreservesValidIncomingCorrelationId()
    {
        var stub = new StubIngestionService();
        var http = new DefaultHttpContext { TraceIdentifier = "trace-fallback" };
        http.Request.Headers["X-Correlation-ID"] = "req-corr-42";
        var controller = new DocumentsController(stub) { ControllerContext = new() { HttpContext = http } };
        using var stream = new MemoryStream("# Coverage\nFire."u8.ToArray());
        var file = new FormFile(stream, 0, stream.Length, "file", "policy.md")
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/markdown"
        };

        var response = await controller.Ingest("POL-1", 1, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), file, default);
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var body = Assert.IsType<IngestDocumentResponse>(ok.Value);
        Assert.Equal("req-corr-42", stub.LastCorrelationId);
        Assert.Equal("req-corr-42", body.CorrelationId);
        Assert.Equal("req-corr-42", http.Response.Headers["X-Correlation-ID"].ToString());
    }

    private sealed class StubIngestionService : ClaimPilot.Application.Interfaces.Documents.IDocumentIngestionService
    {
        public string? LastCorrelationId { get; private set; }

        public Task<ClaimPilot.Application.Interfaces.Documents.IngestionResult> IngestAsync(
            string policyNumber, int version, DateTime effectiveDate, string fileName, string contentType,
            Stream content, CancellationToken ct) => throw new NotSupportedException();

        public Task<ClaimPilot.Application.Interfaces.Documents.IngestionResult> IngestAsync(
            string policyNumber, int version, DateTime effectiveDate, string fileName, string contentType,
            Stream content, string actorId, string correlationId, CancellationToken ct)
        {
            LastCorrelationId = correlationId;
            return Task.FromResult(new ClaimPilot.Application.Interfaces.Documents.IngestionResult
            {
                BatchId = Guid.NewGuid(),
                DocumentReference = fileName,
                Status = DocumentStatus.Completed,
                ChunksCreated = 1,
                ChunksSkipped = 0,
                CorrelationId = correlationId
            });
        }
    }
}
