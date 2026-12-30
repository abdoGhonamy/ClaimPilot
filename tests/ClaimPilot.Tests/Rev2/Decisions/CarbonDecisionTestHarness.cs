using System.Security.Claims;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using ClaimPilot.API.Auth;
using ClaimPilot.API.Controllers;
using ClaimPilot.Application.Interfaces;
using ClaimPilot.Application.Interfaces.Orchestration;
using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Application.Interfaces.Review;
using ClaimPilot.Application.Interfaces.Trace;
using ClaimPilot.Application.Services;
using ClaimPilot.Application.Services.Agents;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using ClaimPilot.Domain.Services;
using ClaimPilot.Infrastructure.Services;
using AuthApprovalAction = ClaimPilot.API.Auth.ApprovalAction;
using DomainClaim = ClaimPilot.Domain.Entities.Claim;
using SecurityClaim = System.Security.Claims.Claim;

namespace ClaimPilot.Tests.Rev2.Decisions;

internal sealed class CarbonInMemoryPolicyRepository : IPolicyRepository
{
    private readonly List<Policy> _policies = new();
    private readonly Dictionary<Guid, List<CoverageItem>> _coverageByVersion = new();
    private readonly Dictionary<Guid, List<Exclusion>> _exclusionsByVersion = new();
    private readonly Dictionary<Guid, List<PolicyChunk>> _chunksByVersion = new();

    public List<CoverageItem> LastSeededCoverageEntities { get; } = new();
    public List<Exclusion> LastSeededExclusionEntities { get; } = new();

    public void SeedPolicy(Policy policy)
    {
        _policies.Add(policy);
        foreach (var v in policy.Versions)
        {
            _coverageByVersion.TryAdd(v.Id, v.CoverageItems.ToList());
            _exclusionsByVersion.TryAdd(v.Id, v.Exclusions.ToList());
            _chunksByVersion.TryAdd(v.Id, v.Chunks.ToList());
        }
    }

    public void SetCoverage(Guid versionId, params CoverageItem[] items)
        => _coverageByVersion[versionId] = items.ToList();

    public void SetExclusions(Guid versionId, params Exclusion[] items)
        => _exclusionsByVersion[versionId] = items.ToList();

    public void SetChunks(Guid versionId, params PolicyChunk[] chunks)
        => _chunksByVersion[versionId] = chunks.ToList();

    public Task<IReadOnlyList<Policy>> GetActiveAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Policy>>(
            _policies.Where(p => p.Status == PolicyStatus.Active).ToList());

    public Task<Policy?> GetByPolicyNumberAsync(string policyNumber, CancellationToken ct)
        => Task.FromResult(_policies.FirstOrDefault(p => p.PolicyNumber == policyNumber));

    public Task<Policy?> GetByIdAsync(Guid id, CancellationToken ct)
        => Task.FromResult(_policies.FirstOrDefault(p => p.Id == id));

    public Task<PolicyVersion?> GetApplicableVersionAsync(Guid policyId, DateTime incidentDate, CancellationToken ct)
    {
        var policy = _policies.FirstOrDefault(p => p.Id == policyId);
        var versions = policy?.Versions ?? Array.Empty<PolicyVersion>();
        return Task.FromResult(ApplicableVersionRule.Select(versions, incidentDate));
    }

    public Task<PolicyVersion?> GetVersionAsync(Guid policyId, int version, CancellationToken ct)
        => Task.FromResult(_policies
            .Where(p => p.Id == policyId)
            .SelectMany(p => p.Versions)
            .FirstOrDefault(v => v.Version == version));

    public Task<IReadOnlyList<PolicyVersion>> GetVersionsAsync(Guid policyId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PolicyVersion>>(_policies
            .Where(p => p.Id == policyId)
            .SelectMany(p => p.Versions)
            .OrderBy(v => v.EffectiveDate)
            .ToList());

    public Task<IReadOnlyList<CoverageItem>> GetCoverageItemsAsync(Guid versionId, CancellationToken ct)
    {
        var items = _coverageByVersion.TryGetValue(versionId, out var list)
            ? list.Where(c => c.IsActive).ToList()
            : new List<CoverageItem>();
        return Task.FromResult<IReadOnlyList<CoverageItem>>(items);
    }

    public Task<IReadOnlyList<Exclusion>> GetExclusionsAsync(Guid versionId, CancellationToken ct)
    {
        var items = _exclusionsByVersion.TryGetValue(versionId, out var list)
            ? list.Where(e => e.IsActive).ToList()
            : new List<Exclusion>();
        return Task.FromResult<IReadOnlyList<Exclusion>>(items);
    }

    public Task<IReadOnlyList<PolicyChunk>> GetChunksAsync(Guid versionId, CancellationToken ct)
    {
        var chunks = _chunksByVersion.TryGetValue(versionId, out var list)
            ? list.OrderBy(c => c.Page).ToList()
            : new List<PolicyChunk>();
        return Task.FromResult<IReadOnlyList<PolicyChunk>>(chunks);
    }

    public Task AddAsync(Policy policy, CancellationToken ct)
    {
        _policies.Add(policy);
        return Task.CompletedTask;
    }

    public Task AddVersionAsync(PolicyVersion version, CancellationToken ct)
    {
        var policy = _policies.First(p => p.Id == version.PolicyId);
        policy.Versions.Add(version);
        return Task.CompletedTask;
    }

    public Task<StructuredSeedResult> SeedStructuredDataAsync(
        Guid policyVersionId,
        IEnumerable<CoverageItem> coverage,
        IEnumerable<Exclusion> exclusions,
        CancellationToken ct)
    {
        var incomingCoverage = coverage.ToList();
        var incomingExclusions = exclusions.ToList();

        LastSeededCoverageEntities.Clear();
        LastSeededCoverageEntities.AddRange(incomingCoverage);
        LastSeededExclusionEntities.Clear();
        LastSeededExclusionEntities.AddRange(incomingExclusions);

        if (!_coverageByVersion.TryGetValue(policyVersionId, out var existingCoverage))
        {
            existingCoverage = new List<CoverageItem>();
            _coverageByVersion[policyVersionId] = existingCoverage;
        }

        if (!_exclusionsByVersion.TryGetValue(policyVersionId, out var existingExclusions))
        {
            existingExclusions = new List<Exclusion>();
            _exclusionsByVersion[policyVersionId] = existingExclusions;
        }

        var covCodes = existingCoverage.Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excCodes = existingExclusions.Select(e => e.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var insertedCov = 0;
        foreach (var c in incomingCoverage)
        {
            if (covCodes.Add(c.Code))
            {
                c.Id = c.Id == Guid.Empty ? Guid.NewGuid() : c.Id;
                existingCoverage.Add(c);
                insertedCov++;
            }
        }

        var insertedExc = 0;
        foreach (var e in incomingExclusions)
        {
            if (excCodes.Add(e.Code))
            {
                e.Id = e.Id == Guid.Empty ? Guid.NewGuid() : e.Id;
                existingExclusions.Add(e);
                insertedExc++;
            }
        }

        return Task.FromResult(new StructuredSeedResult(
            insertedCov,
            incomingCoverage.Count - insertedCov,
            insertedExc,
            incomingExclusions.Count - insertedExc));
    }
}

internal sealed class CarbonInMemoryClaimRepository : IClaimRepository
{
    public List<DomainClaim> Claims { get; } = new();
    public List<ClaimDocument> Documents { get; } = new();
    public List<Decision> Decisions { get; } = new();
    public List<DecisionLetter> Letters { get; } = new();

    public Task<DomainClaim?> GetByNumberAsync(string claimNumber, CancellationToken ct)
        => Task.FromResult(Claims.FirstOrDefault(c => c.ClaimNumber == claimNumber));

    public Task<DomainClaim?> GetByIdAsync(Guid id, CancellationToken ct)
        => Task.FromResult(Claims.FirstOrDefault(c => c.Id == id));

    public Task<IReadOnlyList<DomainClaim>> GetAllAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<DomainClaim>>(Claims.ToList());

    public Task<AdjudicationRun> CreateRunAsync(Guid claimId, CancellationToken ct)
    {
        var claim = Claims.FirstOrDefault(c => c.Id == claimId)
            ?? throw new DomainException($"Claim {claimId} not found.");
        var run = new AdjudicationRun
        {
            Id = Guid.NewGuid(),
            ClaimId = claimId,
            Claim = claim,
            Status = RunStatus.Running,
            StartedAt = DateTime.UtcNow
        };
        claim.Runs.Add(run);
        return Task.FromResult(run);
    }

    public Task<AdjudicationRun?> GetRunAsync(Guid runId, CancellationToken ct)
        => Task.FromResult(Claims.SelectMany(c => c.Runs).FirstOrDefault(r => r.Id == runId));

    public Task<Decision?> GetDecisionForRunAsync(Guid runId, CancellationToken ct)
        => Task.FromResult(Decisions
            .Where(d => d.AdjudicationRunId == runId)
            .OrderByDescending(d => d.CreatedAt)
            .FirstOrDefault());

    public Task AddLetterAsync(DecisionLetter letter, CancellationToken ct)
    {
        Letters.Add(letter);
        return Task.CompletedTask;
    }

    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;

    public Task AddAsync(DomainClaim claim, CancellationToken ct)
    {
        Claims.Add(claim);
        return Task.CompletedTask;
    }

    public Task<string> GenerateClaimNumberAsync(CancellationToken ct)
        => Task.FromResult($"CLAIM-2026-{Claims.Count + 1:D3}");

    public Task<ClaimDocument> AddDocumentAsync(ClaimDocument document, CancellationToken ct)
    {
        Documents.Add(document);
        Claims.FirstOrDefault(c => c.Id == document.ClaimId)?.Documents.Add(document);
        return Task.FromResult(document);
    }

    public Task<bool> HasDocumentsAsync(Guid claimId, CancellationToken ct)
        => Task.FromResult(Documents.Any(d => d.ClaimId == claimId));
}

internal sealed class CarbonInMemoryTraceService : ITraceService
{
    public List<TraceRecord> Records { get; } = new();

    public Task WriteAsync(
        string runId,
        string entityType,
        string action,
        string? entityId = null,
        string? actorId = null,
        string? before = null,
        string? after = null,
        string? correlationId = null,
        string? message = null,
        CancellationToken ct = default)
    {
        Records.Add(new TraceRecord(
            runId,
            entityType,
            entityId,
            action,
            actorId,
            before,
            after,
            correlationId,
            DateTime.UtcNow,
            message));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TraceRecord>> GetRunAsync(string runId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<TraceRecord>>(
            Records.Where(r => r.RunId == runId).ToList());
}

internal sealed class CarbonRealisticToolRegistry : IToolRegistry
{
    private readonly CarbonInMemoryPolicyRepository _policies;
    private readonly CarbonInMemoryClaimRepository _claims;
    private readonly IAuditService _audit;
    private readonly CarbonInMemoryTraceService _trace;

    public CarbonRealisticToolRegistry(
        CarbonInMemoryPolicyRepository policies,
        CarbonInMemoryClaimRepository claims,
        IAuditService audit,
        CarbonInMemoryTraceService trace)
    {
        _policies = policies;
        _claims = claims;
        _audit = audit;
        _trace = trace;
    }

    public IReadOnlyList<ToolDefinition> Definitions => Array.Empty<ToolDefinition>();

    public ToolDefinition GetDefinition(ToolName name) => new() { Name = name, Description = name.ToString() };

    public async Task<ToolCallRecord> ExecuteAsync(
        ToolName name,
        AgentType agentType,
        IReadOnlyDictionary<string, string> parameters,
        Guid runId,
        string? correlationId,
        CancellationToken ct)
    {
        if (!AgentToolMap.AllowedFor(agentType).Contains(name))
        {
            return Fail(name, parameters, $"Tool '{name}' not allowed for '{agentType}'.");
        }

        var inputJson = JsonSerializer.Serialize(parameters);
        try
        {
            string outputJson = name switch
            {
                ToolName.RetrievePolicyVersioned => await RetrievePolicyVersionedAsync(parameters, ct),
                ToolName.ListCoverageItems => await ListCoverageItemsAsync(parameters, ct),
                ToolName.CheckExclusion => await CheckExclusionAsync(parameters, ct),
                ToolName.RecordAnomaly => await RecordAnomalyAsync(parameters, runId, ct),
                ToolName.DraftAdjudication => await DraftAdjudicationAsync(parameters, runId, ct),
                _ => throw new DomainException($"Unknown tool {name}")
            };

            await _trace.WriteAsync(runId.ToString(), "ToolCall", name.ToString(), runId.ToString(),
                before: inputJson, after: outputJson, correlationId: correlationId, ct: ct);

            return new ToolCallRecord
            {
                Id = Guid.NewGuid(),
                Tool = name,
                InputJson = inputJson,
                OutputJson = outputJson,
                Succeeded = true,
                StartedAt = DateTime.UtcNow,
                EndedAt = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            await _trace.WriteAsync(runId.ToString(), "ToolCall", name.ToString(), runId.ToString(),
                before: inputJson, after: $"error: {ex.Message}", correlationId: correlationId, ct: ct);
            return Fail(name, parameters, ex.Message);
        }
    }

    private async Task<string> RetrievePolicyVersionedAsync(IReadOnlyDictionary<string, string> p, CancellationToken ct)
    {
        var policyNumber = p["policy_number"];
        var incidentDate = DateTime.SpecifyKind(DateTime.Parse(p["incident_date"]), DateTimeKind.Utc);
        var policy = await _policies.GetByPolicyNumberAsync(policyNumber, ct)
            ?? throw new DomainException($"Policy '{policyNumber}' not found.");
        var version = await _policies.GetApplicableVersionAsync(policy.Id, incidentDate, ct)
            ?? throw new PolicyVersionNotFoundException(policyNumber, incidentDate);

        var coverage = (await _policies.GetCoverageItemsAsync(version.Id, ct)).Where(c => c.IsActive).ToList();
        var deductible = coverage.FirstOrDefault(c => c.Type == CoverageType.Deductible && c.Amount is >= 0m)?.Amount;
        var exclusions = (await _policies.GetExclusionsAsync(version.Id, ct))
            .Where(e => e.IsActive)
            .Select(e => new PolicyExclusionLine(e.Code, e.Name, e.Description))
            .ToList();

        var match = new PolicyMatchResult(
            policy.Id,
            version.Id,
            version.Version,
            version.EffectiveDate,
            coverage.Select(c => new CoverageLine(c.Code, c.Name, c.Amount, deductible, c.PercentageRate, c.Description ?? string.Empty)).ToList(),
            exclusions);

        return JsonSerializer.Serialize(match);
    }

    private async Task<string> ListCoverageItemsAsync(IReadOnlyDictionary<string, string> p, CancellationToken ct)
    {
        var versionId = Guid.Parse(p["version_id"]);
        var coverage = (await _policies.GetCoverageItemsAsync(versionId, ct)).Where(c => c.IsActive).ToList();
        return JsonSerializer.Serialize(coverage.Select(c => new CoverageLine(
            c.Code,
            c.Name,
            c.Amount,
            c.Type == CoverageType.Deductible ? c.Amount : null,
            c.PercentageRate,
            c.Description ?? string.Empty)).ToList());
    }

    private async Task<string> CheckExclusionAsync(IReadOnlyDictionary<string, string> p, CancellationToken ct)
    {
        var policy = await _policies.GetByPolicyNumberAsync(p["policy_number"], ct)
            ?? throw new DomainException("Policy not found.");
        var version = await _policies.GetVersionAsync(policy.Id, int.Parse(p["version"]), ct)
            ?? throw new DomainException("Version not found.");
        var exclusions = await _policies.GetExclusionsAsync(version.Id, ct);
        var exclusion = exclusions.FirstOrDefault(e => e.Code == p["exclusion_code"]);
        if (exclusion is null)
            return JsonSerializer.Serialize(new ExclusionCheckResult(false, p["exclusion_code"], null, "Not found"));

        var claimText = p["claim_description"];
        var tokens = exclusion.Description
            .ToLowerInvariant()
            .Split(new[] { ' ', ',', ';', '.', '(', ')', '-' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length >= 4 && w is not ("coverage" or "policy" or "insured" or "vehicle" or "damage" or "under" or "covered"))
            .Distinct()
            .ToList();
        var hit = tokens.Any(t => claimText.Contains(t, StringComparison.OrdinalIgnoreCase));

        return JsonSerializer.Serialize(new ExclusionCheckResult(
            hit,
            exclusion.Code,
            exclusion.Name,
            hit ? $"Exclusion '{exclusion.Code}' ({exclusion.Name}) text: {exclusion.Description}" : "No match"));
    }

    private async Task<string> RecordAnomalyAsync(IReadOnlyDictionary<string, string> p, Guid runId, CancellationToken ct)
    {
        var run = await _claims.GetRunAsync(runId, ct) ?? throw new DomainException("Run not found");
        Enum.TryParse<AnomalySeverity>(p["severity"], true, out var severity);
        var anomaly = new Anomaly
        {
            Id = Guid.NewGuid(),
            AdjudicationRunId = runId,
            AdjudicationRun = run,
            Type = p["type"],
            Severity = severity,
            Description = p["description"],
            Evidence = p.TryGetValue("evidence", out var ev) ? ev : null
        };
        run.Anomalies.Add(anomaly);
        return JsonSerializer.Serialize(new { recorded = true, anomaly_id = anomaly.Id });
    }

    private async Task<string> DraftAdjudicationAsync(IReadOnlyDictionary<string, string> p, Guid runId, CancellationToken ct)
    {
        var run = await _claims.GetRunAsync(runId, ct) ?? throw new DomainException("Run not found");
        var decisionJson = p["decision_json"];
        if (!CarbonDraftDecision.TryParseDraft(decisionJson, out var parsed, out var error) || parsed is null)
            throw new ValidationException(error ?? "Invalid draft decision JSON.");

        var decision = new Decision
        {
            Id = Guid.NewGuid(),
            AdjudicationRunId = run.Id,
            AdjudicationRun = run,
            DecisionType = parsed.DecisionType,
            ApprovedAmount = parsed.ProposedAmount,
            Rationale = parsed.NormalizedJson,
            CitationsJson = parsed.CitationsJson,
            IsFinal = false
        };
        run.Decisions.Add(decision);
        _claims.Decisions.Add(decision);

        await _audit.RecordAsync(new AuditLogEntry(
            "Decision",
            decision.Id,
            "DraftCreated",
            ActorId: "system",
            After: parsed.NormalizedJson,
            RunId: runId.ToString()), ct);

        return JsonSerializer.Serialize(new DraftAdjudicationResult(true, $"draft_id={decision.Id}", null));
    }

    private static ToolCallRecord Fail(ToolName name, IReadOnlyDictionary<string, string> parameters, string error)
        => new()
        {
            Id = Guid.NewGuid(),
            Tool = name,
            InputJson = JsonSerializer.Serialize(parameters),
            OutputJson = $"error: {error}",
            Succeeded = false,
            Error = error,
            StartedAt = DateTime.UtcNow,
            EndedAt = DateTime.UtcNow
        };
}

internal sealed class CarbonWorkspaceHarness
{
    public CarbonInMemoryPolicyRepository Policies { get; } = new();
    public CarbonInMemoryClaimRepository Claims { get; } = new();
    public FakeApprovalRepository Approvals { get; } = new();
    public FakeAuditService Audit { get; } = new();
    public CarbonInMemoryTraceService Trace { get; } = new();
    public FakeUsageTracker Usage { get; } = new();
    public AuthorityService Authority { get; }
    public IApprovalQueueReader QueueReader { get; }
    public ApprovalService ApprovalService { get; }
    public SupervisorOrchestrator Orchestrator { get; }
    public FakeLLMProvider Llm { get; } = new() { NextText = "Evidence-based draft rationale from the pinned policy wording." };

    public CarbonWorkspaceHarness()
    {
        Authority = new AuthorityService(Options.Create(new ApprovalAuthorityOptions
        {
            Adjuster = 10_000m,
            Supervisor = 100_000m,
            Director = 1_000_000_000m
        }));

        QueueReader = new ReviewQueueReader(Approvals, Claims);
        ApprovalService = new ApprovalService(Approvals, Audit, Claims, NullLogger<ApprovalService>.Instance, Authority);

        var tools = new CarbonRealisticToolRegistry(Policies, Claims, Audit, Trace);
        var sink = new OrchestrationEventSink();
        Orchestrator = new SupervisorOrchestrator(
            Options.Create(new OrchestratorOptions()),
            Policies,
            Claims,
            new DeterministicAdjudicationEngine(),
            Approvals,
            Authority,
            Trace,
            Audit,
            Usage,
            sink,
            new CoverageMatcherAgent(tools, Llm, sink),
            new ExclusionAnalystAgent(tools, Llm, sink),
            new AnomalyDetectorAgent(tools, sink),
            new AdjudicationDrafterAgent(Llm, tools, sink),
            NullLogger<SupervisorOrchestrator>.Instance);
    }

    public ReviewController BuildReviewController(string username, params string[] roles)
    {
        var user = BuildPrincipal(username, roles);
        return new ReviewController(QueueReader, ApprovalService, Trace, Authority)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            }
        };
    }

    public PoliciesController BuildPoliciesController(string username = "supervisor", params string[] roles)
    {
        var effectiveRoles = roles.Length == 0 ? new[] { "Supervisor", "Adjuster" } : roles;
        return new PoliciesController(Policies, Audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(username, effectiveRoles) }
            }
        };
    }

    public async Task<AuthorizationFilterContext> RunAuthorityFilterAsync(
        ClaimsPrincipal user,
        Guid approvalItemId,
        AuthApprovalAction action,
        object? jsonBody = null)
    {
        var http = new DefaultHttpContext { User = user };
        http.Request.RouteValues["approvalItemId"] = approvalItemId.ToString();
        if (jsonBody is not null)
        {
            var payload = JsonSerializer.Serialize(jsonBody);
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
            http.Request.ContentType = "application/json";
        }

        http.RequestServices = new ServiceCollection()
            .AddSingleton<IApprovalQueueReader>(QueueReader)
            .AddSingleton<IAuthorityService>(Authority)
            .AddSingleton<IClaimRepository>(Claims)
            .AddSingleton<ILogger<RequireApprovalAuthorityAttribute>>(NullLogger<RequireApprovalAuthorityAttribute>.Instance)
            .BuildServiceProvider();

        var filterContext = new AuthorizationFilterContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>());

        await new RequireApprovalAuthorityAttribute(action).OnAuthorizationAsync(filterContext);
        return filterContext;
    }

    public static ClaimsPrincipal BuildPrincipal(string username, params string[] roles)
    {
        var identity = new ClaimsIdentity("test");
        identity.AddClaim(new SecurityClaim(ClaimTypes.Name, username));
        foreach (var role in roles)
            identity.AddClaim(new SecurityClaim(ClaimTypes.Role, role));
        return new ClaimsPrincipal(identity);
    }

    public DomainClaim AddClaim(
        string policyNumber,
        DateTime incidentDateUtc,
        decimal amount,
        string description = "Rear-end collision during evening commute causing bumper and trunk damage.")
    {
        var claim = new DomainClaim
        {
            Id = Guid.NewGuid(),
            ClaimNumber = $"CLAIM-2026-{Claims.Claims.Count + 1:D3}",
            PolicyNumber = policyNumber,
            IncidentDate = DateTime.SpecifyKind(incidentDateUtc, DateTimeKind.Utc),
            ClaimAmount = amount,
            Description = description,
            Status = ClaimStatus.Submitted,
            CreatedAt = DateTime.UtcNow
        };
        Claims.Claims.Add(claim);
        return claim;
    }
}
