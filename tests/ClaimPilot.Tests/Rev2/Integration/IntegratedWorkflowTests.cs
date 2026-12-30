using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using ClaimPilot.API.Controllers;
using ClaimPilot.API.Dtos;
using ClaimPilot.Application;
using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Application.Interfaces.Orchestration;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using ClaimPilot.Infrastructure;
using ClaimPilot.Infrastructure.Data;
using ClaimPilot.Infrastructure.Services;
using ClaimPilot.Tests.Rev2.Ingestion;

namespace ClaimPilot.Tests.Rev2.Integration;

[Collection("Rev2 Postgres"), Trait("Category", "Postgres")]
public sealed class IntegratedWorkflowTests
{
    private readonly string number = $"INTEGRATION-{Guid.NewGuid():N}";
    private static readonly DateTime Effective = new(2020, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    private static ServiceProvider Services(EmbeddingEndpoint? endpoint = null, IInterceptor? interceptor = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = Environment.GetEnvironmentVariable("CLAIMPILOT_TEST_DB"),
            ["AI:Provider"] = endpoint == null ? "Deterministic" : "Gemini",
            ["Gemini:ApiKey"] = "test-only",
            ["Gemini:BaseUrl"] = "https://gemini.invalid/",
            ["Ollama:BaseUrl"] = "https://ollama.invalid/"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config)
            .AddInfrastructure(config).AddApplication(config);
        if (interceptor != null) services.AddDbContext<AppDbContext>(o => o.AddInterceptors(interceptor));
        if (endpoint != null)
        {
            services.AddHttpClient(nameof(OllamaEmbeddingProvider)).ConfigurePrimaryHttpMessageHandler(() => endpoint);
            services.AddHttpClient(nameof(GeminiEmbeddingProvider)).ConfigurePrimaryHttpMessageHandler(() => endpoint);
        }
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static T Controller<T>(IServiceProvider services) where T : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<T>(services);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Name, "test-director"), new Claim(ClaimTypes.Role, "Director")], "test"));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = services, User = principal }
        };
        return controller;
    }

    private static T Ok<T>(ActionResult<T> response)
        => Assert.IsType<T>(Assert.IsType<OkObjectResult>(response.Result).Value);

    private async Task<IngestionResult> Upload(IServiceProvider services)
    {
        var ingest = services.GetRequiredService<IDocumentIngestionService>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("# Perils\nFlood damage is covered."));
        return await ingest.IngestAsync(number, 0, Effective, "test.md", "text/markdown", stream,
            "test-director", number, default);
    }

    private async Task<RunResult> Run(ServiceProvider root, decimal amount, string cause)
    {
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var claim = new Domain.Entities.Claim
        {
            ClaimNumber = Guid.NewGuid().ToString(), PolicyNumber = number,
            IncidentDate = Effective, ClaimAmount = amount, Description = $"Property damage from {cause} at the residence."
        };
        db.Claims.Add(claim);
        await db.SaveChangesAsync();
        var result = await sp.GetRequiredService<IClaimsOrchestrator>().RunAsync(claim.Id, number, default);
        Assert.False(result.Degraded, result.Summary);
        Assert.Equal(0, result.PolicyVersion);
        Assert.Equal(Effective, result.EffectiveDate);
        Assert.Null(sp.GetRequiredService<IAiPipelineContext>().RunId);
        return result;
    }

    [PostgresFact]
    public async Task TextFirstThenTermsThenVerifiedExclusionAndReviewedOverride()
    {
        await using var root = Services();
        await root.GetRequiredService<UsageEventForwarder>().StartAsync(default);
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        page.AddText("Covered Perils", 12, new PdfPoint(60, 700), font);
        page.AddText("Fire damage is covered.", 12, new PdfPoint(60, 680), font);
        builder.AddPage(PageSize.A4).AddText("Flood damage is covered.", 12, new PdfPoint(60, 700), font);
        using var text = new MemoryStream(builder.Build());
        var withPages = sp.GetRequiredService<IDocumentIngestionService>();
        Assert.Equal(2, (await withPages.IngestAsync(number, 0, Effective, "two.pdf", "application/pdf",
            text, "test-director", number, default)).ChunksCreated);
        var policies = Controller<PoliciesController>(sp);
        async Task<PolicyWordingDto> Wording() => Assert.Single(Ok(await policies.Get(number, default)).Wordings);
        var wording = await Wording();
        Assert.True(wording.IsSearchable);
        Assert.False(wording.IsAdjudicationReady);
        var grounded = new FakeLLMProvider { NextText = "Flood damage is covered. [source: Covered Perils/Covered Perils]" };
        var answer = await ActivatorUtilities.CreateInstance<AskService>(sp, grounded)
            .AskAsync("Flood", number, Effective, default);
        Assert.False(answer.Refused, answer.RefusalReason);
        Assert.Equal(2, Assert.Single(answer.Citations).Page);

        var manual = await Run(root, 150000, "flood");
        Assert.Null(manual.ProposedPayout);
        var id = manual.ApprovalItemId!.Value;
        var review = Controller<ReviewController>(sp);
        var detail = Ok(await review.Get(id, default));
        Assert.Equal(AssigneeRole.Director, detail.AssignedTo);
        Assert.Null(detail.ProposedAmount);
        Assert.Contains("InsufficientInformation", detail.CurrentDraftJson);
        var explanation = Ok(await review.Explanation(id, default));
        Assert.Contains(explanation.Anomalies, a => a.Type == "missing_structured_coverage");
        Assert.Contains("Manual review", explanation.InsufficiencyReason);
        var service = sp.GetRequiredService<IApprovalService>();
        Task Approve() => service.ApproveAsync(id, new ApproveRequest("test-director", null), default);
        Task ReReview() => service.ReReviewAsync(id, new ReReviewRequest("test-director", "reviewed"), default);
        await Assert.ThrowsAsync<InvalidStateTransitionException>(Approve);
        await Assert.ThrowsAsync<InvalidStateTransitionException>(ReReview);
        Assert.False(await db.ApprovalHistories.AnyAsync(h => h.ApprovalItemId == id));
        Assert.False(await db.DecisionLetters.AnyAsync(l => l.Decision.AdjudicationRunId == manual.RunId));
        const string edit = """{"decision":"Approve","proposed_amount":4500,"rationale":"Manual verification"}""";
        await review.Edit(id, new ReviewEditBody("verified", edit, 4500), default);
        await ReReview();
        await Approve();
        db.ChangeTracker.Clear();
        var final = await db.Decisions.SingleAsync(d => d.AdjudicationRunId == manual.RunId);
        Assert.True(final.IsFinal);
        Assert.Equal(DecisionType.Approve, final.DecisionType);
        Assert.Equal(4500, final.ApprovedAmount);
        Assert.Equal(edit, final.Rationale);
        Assert.Equal(3, await db.ApprovalHistories.CountAsync(h => h.ApprovalItemId == id));
        Assert.Contains("$4,500.00", (await db.DecisionLetters.SingleAsync(l => l.DecisionId == final.Id)).LetterText);

        var terms = new SeedStructuredDataRequest([
            new(" LIMIT ", "Limit", "Limit", 5000, null, null),
            new("limit", "Duplicate", "Limit", 6000, null, null),
            new("ded", "Deductible", "Deductible", 500, null, null)],
            [new("war", "War", "Warfare"), new(" WAR ", "Duplicate", "Warfare")]);
        Assert.Equal(new SeedStructuredDataResponse(2, 1, 1, 1),
            Ok(await policies.SeedStructuredData(number, 0, terms, default)));
        Assert.True((await Wording()).IsAdjudicationReady);
        var covered = await Run(root, 6200, "flood");
        Assert.Equal(manual.PolicyVersionId, covered.PolicyVersionId);
        Assert.Equal(5000m, covered.ProposedPayout);
        Assert.True(await db.UsageRecords.AnyAsync(u => u.RunId == covered.RunId.ToString() && u.CorrelationId == number));
        var excluded = await Run(root, 6200, "warfare");
        Assert.Equal(0m, excluded.ProposedPayout);
        Assert.Equal(DecisionType.Reject, (await db.Decisions.SingleAsync(d => d.AdjudicationRunId == excluded.RunId)).DecisionType);
    }

    private sealed class FailLetter : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<Domain.Entities.DecisionLetter>()
                .Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("simulated letter failure");
            return ValueTask.FromResult(result);
        }
    }

    [PostgresFact]
    public async Task LetterFailureRollsBackHistoryStatusAndFinalDecisionThenAllowsRetry()
    {
        await using var root = Services();
        await using var scope = root.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        await Upload(sp);
        var policies = Controller<PoliciesController>(sp);
        Ok(await policies.SeedStructuredData(number, 0, new SeedStructuredDataRequest(
            [new("LIMIT", "Limit", "Limit", 5000, null, null)], []), default));
        var run = await Run(root, 6200, "flood");
        var id = run.ApprovalItemId!.Value;
        var command = new ApproveRequest("test-director", "verified");
        await using (var faulting = Services(interceptor: new FailLetter()))
        {
            await using var failing = faulting.CreateAsyncScope();
            var service = failing.ServiceProvider.GetRequiredService<IApprovalService>();
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApproveAsync(id, command, default));
            Assert.Equal("simulated letter failure", error.Message);
        }

        await using var fresh = root.CreateAsyncScope();
        var check = fresh.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(ApprovalStatus.Pending, (await check.ApprovalItems.SingleAsync(i => i.Id == id)).Status);
        Assert.False(await check.ApprovalHistories.AnyAsync(h => h.ApprovalItemId == id));
        Assert.False(await check.AuditLogs.AnyAsync(a => a.EntityId == id && a.Action == "Approved"));
        Assert.False((await check.Decisions.SingleAsync(d => d.AdjudicationRunId == run.RunId)).IsFinal);
        Assert.Null((await check.AdjudicationRuns.SingleAsync(r => r.Id == run.RunId)).FinalDecisionId);
        Assert.False(await check.DecisionLetters.AnyAsync(l => l.Decision.AdjudicationRunId == run.RunId));
        await fresh.ServiceProvider.GetRequiredService<IApprovalService>().ApproveAsync(id, command, default);
        Assert.Equal(1, await check.DecisionLetters.CountAsync(l => l.Decision.AdjudicationRunId == run.RunId));
    }

    private sealed class EmbeddingEndpoint : HttpMessageHandler
    {
        public bool Offline = true;
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (Offline) throw new HttpRequestException("offline");
            var vector = Enumerable.Repeat(.25f, 768).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.Host == "ollama.invalid"
                    ? JsonContent.Create(new { embedding = vector, prompt_eval_count = 5 })
                    : JsonContent.Create(new { embedding = new { values = vector } })
            });
        }
    }

    [PostgresFact]
    public async Task ProviderRecoveryUsesOneUsageRowPerHttpAttemptAndRestoresTheOuterScope()
    {
        var http = new EmbeddingEndpoint();
        await using var root = Services(http);
        await root.GetRequiredService<UsageEventForwarder>().StartAsync(default);
        var pipeline = root.GetRequiredService<IAiPipelineContext>();
        using var outer = pipeline.BeginRun("outer", number);
        for (var i = 0; i < 4; i++)
        {
            await using var scope = root.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<AppDbContext>();
            if (i == 0) await db.Database.MigrateAsync();
            http.Offline = i == 0;
            var result = await Upload(sp);
            Assert.Equal("outer", pipeline.RunId);
            Assert.Equal(i == 0 ? 1 : 0, result.ChunksCreated);
            Assert.Equal(i == 0 ? 0 : 1, result.ChunksSkipped);
            var run = result.BatchId.ToString();
            Assert.Equal(i < 2 ? 2 : 0, await db.UsageRecords.CountAsync(u => u.RunId == run && u.CorrelationId == number));
            Assert.Equal(i == 0 ? 1 : 3, await db.PolicyChunkEmbeddings.CountAsync(
                e => e.PolicyChunk.PolicyVersion.Policy.PolicyNumber == number));
            Assert.True(await db.AuditLogs.AnyAsync(a => a.RunId == run && a.CorrelationId == number && a.ActorId == "test-director"));
        }
        Assert.Equal(4, http.Calls);
    }
}
