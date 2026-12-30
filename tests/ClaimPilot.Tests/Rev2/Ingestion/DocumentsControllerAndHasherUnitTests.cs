using System.Security.Claims;
using System.Text;

using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

using ClaimPilot.API.Controllers;
using ClaimPilot.API.Dtos;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;
using ClaimPilot.Infrastructure.Services;
using ClaimPilot.Infrastructure.Services.Documents;
using SecurityClaim = System.Security.Claims.Claim;

namespace ClaimPilot.Tests.Rev2.Ingestion;

public sealed class DocumentsControllerAndHasherUnitTests
{
    private sealed class StubIngestionService : IDocumentIngestionService
    {
        public string? LastPolicyNumber { get; private set; }
        public int? LastVersion { get; private set; }
        public DateTime? LastEffectiveDate { get; private set; }
        public string? LastActorId { get; private set; }
        public string? LastCorrelationId { get; private set; }
        public Func<CancellationToken, Task<IngestionResult>>? Handler { get; set; }

        public Task<IngestionResult> IngestAsync(
            string policyNumber,
            int version,
            DateTime effectiveDate,
            string fileName,
            string contentType,
            Stream content,
            CancellationToken ct)
            => IngestAsync(policyNumber, version, effectiveDate, fileName, contentType, content, null, null, ct);

        public Task<IngestionResult> IngestAsync(
            string policyNumber,
            int version,
            DateTime effectiveDate,
            string fileName,
            string contentType,
            Stream content,
            string? actorId,
            string? correlationId,
            CancellationToken ct)
        {
            LastPolicyNumber = policyNumber;
            LastVersion = version;
            LastEffectiveDate = effectiveDate;
            LastActorId = actorId;
            LastCorrelationId = correlationId;

            if (Handler is not null)
                return Handler(ct);

            return Task.FromResult(new IngestionResult
            {
                DocumentReference = fileName,
                Status = DocumentStatus.Completed,
                ChunksCreated = 2,
                ChunksSkipped = 0,
                CorrelationId = correlationId
            });
        }
    }

    private static DocumentsController BuildController(
        IDocumentIngestionService service,
        string? correlationHeader = null,
        string username = "adjuster")
    {
        var http = new DefaultHttpContext();
        var identity = new ClaimsIdentity("test");
        identity.AddClaim(new SecurityClaim(ClaimTypes.Name, username));
        identity.AddClaim(new SecurityClaim(ClaimTypes.Role, "Adjuster"));
        http.User = new ClaimsPrincipal(identity);
        if (correlationHeader is not null)
            http.Request.Headers["X-Correlation-Id"] = correlationHeader;

        return new DocumentsController(service, NullLogger<DocumentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static FormFile MakeMarkdownFile(string content = "# Exclusions\nFlood is excluded.", string fileName = "policy.md")
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var stream = new MemoryStream(bytes);
        return new FormFile(stream, 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "text/markdown"
        };
    }

    [Fact]
    public async Task Ingest_TrimsPolicyNumber_AllowsVersionZero_AndNormalizesDateOnlyToUtc()
    {
        var stub = new StubIngestionService();
        var controller = BuildController(stub, correlationHeader: "corr-v0");

        var dateOnly = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Unspecified);
        var action = await controller.Ingest("  AUT-2026  ", 0, dateOnly, MakeMarkdownFile(), CancellationToken.None);

        var ok = action.Result.Should().BeOfType<OkObjectResult>().Subject;
        var dto = ok.Value.Should().BeOfType<IngestDocumentResponse>().Subject;
        dto.Status.Should().Be(DocumentStatus.Completed);
        dto.CorrelationId.Should().Be("corr-v0");

        stub.LastPolicyNumber.Should().Be("AUT-2026");
        stub.LastVersion.Should().Be(0);
        stub.LastEffectiveDate.Should().Be(new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc));
        stub.LastEffectiveDate!.Value.Kind.Should().Be(DateTimeKind.Utc);
        stub.LastActorId.Should().Be("adjuster");
    }

    [Fact]
    public async Task Ingest_ConvertsLocalEffectiveDateToUtc()
    {
        var stub = new StubIngestionService();
        var controller = BuildController(stub);

        var localDate = new DateTime(2026, 7, 1, 14, 30, 0, DateTimeKind.Local);
        var expectedUtc = localDate.ToUniversalTime();

        var action = await controller.Ingest("AUT-LOCAL", 1, localDate, MakeMarkdownFile(), CancellationToken.None);

        action.Result.Should().BeOfType<OkObjectResult>();
        stub.LastEffectiveDate.Should().Be(expectedUtc);
        stub.LastEffectiveDate!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Ingest_BlankPolicyNumber_Returns400WithSafeErrorAndCorrelationId(string? badPolicy)
    {
        var controller = BuildController(new StubIngestionService(), correlationHeader: "corr-blank");

        var action = await controller.Ingest(badPolicy, 1, new DateTime(2026, 1, 1), MakeMarkdownFile(), CancellationToken.None);

        var bad = action.Result.Should().BeOfType<BadRequestObjectResult>().Subject;
        var dto = bad.Value.Should().BeOfType<IngestDocumentResponse>().Subject;
        dto.Status.Should().Be(DocumentStatus.Failed);
        dto.Error.Should().NotBeNullOrWhiteSpace();
        dto.CorrelationId.Should().Be("corr-blank");
    }

    [Fact]
    public async Task Ingest_TooLongPolicyNumber_Returns400()
    {
        var controller = BuildController(new StubIngestionService());
        var over64 = new string('P', 65);

        var action = await controller.Ingest(over64, 1, new DateTime(2026, 1, 1), MakeMarkdownFile(), CancellationToken.None);

        action.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Ingest_NegativeVersion_MissingDate_AndEmptyFile_Return400()
    {
        var controller = BuildController(new StubIngestionService());

        (await controller.Ingest("AUT-2026", -1, new DateTime(2026, 1, 1), MakeMarkdownFile(), CancellationToken.None))
            .Result.Should().BeOfType<BadRequestObjectResult>();

        (await controller.Ingest("AUT-2026", 1, null, MakeMarkdownFile(), CancellationToken.None))
            .Result.Should().BeOfType<BadRequestObjectResult>();

        (await controller.Ingest("AUT-2026", 1, default(DateTime), MakeMarkdownFile(), CancellationToken.None))
            .Result.Should().BeOfType<BadRequestObjectResult>();

        var emptyFile = MakeMarkdownFile(string.Empty, "empty.md");
        (await controller.Ingest("AUT-2026", 1, new DateTime(2026, 1, 1), emptyFile, CancellationToken.None))
            .Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [InlineData(IngestionFailureKind.UnsupportedFileType)]
    [InlineData(IngestionFailureKind.UnextractableDocument)]
    public async Task Ingest_UnsupportedOrUnextractable_Returns422WithSafeError(IngestionFailureKind kind)
    {
        var stub = new StubIngestionService
        {
            Handler = _ => Task.FromResult(new IngestionResult
            {
                DocumentReference = "scan.pdf",
                Status = DocumentStatus.Failed,
                FailureKind = kind,
                Error = "No extractable text was found.",
                CorrelationId = "corr-422"
            })
        };
        var controller = BuildController(stub, correlationHeader: "corr-422");

        var action = await controller.Ingest("AUT-2026", 1, new DateTime(2026, 1, 1), MakeMarkdownFile("x", "scan.pdf"), CancellationToken.None);

        var unprocessable = action.Result.Should().BeOfType<UnprocessableEntityObjectResult>().Subject;
        var dto = unprocessable.Value.Should().BeOfType<IngestDocumentResponse>().Subject;
        dto.Status.Should().Be(DocumentStatus.Failed);
        dto.CorrelationId.Should().Be("corr-422");
        dto.Error.Should().Be("No extractable text was found.");
    }

    [Fact]
    public async Task Ingest_UnexpectedDatabaseFailure_Returns500WithoutLeakingRawDbMessage()
    {
        var stub = new StubIngestionService
        {
            Handler = _ => throw new InvalidOperationException("23505: duplicate key value violates constraint \"IX_Policies_PolicyNumber\" DETAIL: Key=(AUT-1)")
        };
        var controller = BuildController(stub, correlationHeader: "corr-500");

        var action = await controller.Ingest("AUT-1", 1, new DateTime(2026, 1, 1), MakeMarkdownFile(), CancellationToken.None);

        var serverError = action.Result.Should().BeOfType<ObjectResult>().Subject;
        serverError.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        var dto = serverError.Value.Should().BeOfType<IngestDocumentResponse>().Subject;
        dto.Status.Should().Be(DocumentStatus.Failed);
        dto.CorrelationId.Should().Be("corr-500");
        dto.Error.Should().NotContain("23505").And.NotContain("IX_Policies_PolicyNumber");
    }

    [Fact]
    public async Task Ingest_PropagatesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        var stub = new StubIngestionService
        {
            Handler = ct =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Should have cancelled.");
            }
        };
        var controller = BuildController(stub);

        var act = () => controller.Ingest("AUT-CANCEL", 1, new DateTime(2026, 1, 1), MakeMarkdownFile(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void Clean_NormalizesCrlfCrTabsAndNbsp_WithoutJoiningWords()
    {
        var input = "Deductible\t$500\r\nLimit\u00A0$5,000\rCoinsurance\t80%";

        var cleaned = DocumentIngestionService.Clean(input);

        cleaned.Should().Be("Deductible $500\nLimit $5,000\nCoinsurance 80%");
    }

    [Fact]
    public void PolicyContentHasher_RecognizesCanonicalAndLegacyHashes_AndKeepsDistinctClausesDistinct()
    {
        const string policy = "AUT-2022";
        const int version = 1;
        const string section = "Conditions";
        const string clauseA = "Notice Clause A";
        const string clauseB = "Notice Clause B";
        const string content = "Written notice must be provided within 30 days.";

        var canonicalA = PolicyContentHasher.ComputeCanonical(section, clauseA, content);
        var legacyIngestA = PolicyContentHasher.ComputeLegacyIngestion(policy, version, section, clauseA, content);
        var legacySeed = PolicyContentHasher.ComputeLegacySeed(content);

        canonicalA.Should().HaveLength(64).And.Be(canonicalA.ToLowerInvariant());
        canonicalA.Should().NotBe(legacyIngestA).And.NotBe(legacySeed);

        // Exact location + content matches all 3 formats:
        PolicyContentHasher.MatchRank(section, clauseA, content, canonicalA, policy, version, section, clauseA, content)
            .Should().Be(1);
        PolicyContentHasher.MatchRank(section, clauseA, content, legacyIngestA, policy, version, section, clauseA, content)
            .Should().Be(2);
        PolicyContentHasher.MatchRank(section, clauseA, content, legacySeed, policy, version, section, clauseA, content)
            .Should().Be(3);

        // Distinct clause with identical boilerplate text MUST NOT match legacy seed hash:
        PolicyContentHasher.MatchRank(section, clauseA, content, legacySeed, policy, version, section, clauseB, content)
            .Should().Be(0);
        PolicyContentHasher.ComputeCanonical(section, clauseA, content)
            .Should().NotBe(PolicyContentHasher.ComputeCanonical(section, clauseB, content));
    }

    [Fact]
    public void DeterministicEmbeddingGenerator_ProducesNormalized768FiniteVectors_AndRejectsInvalidOnes()
    {
        var v1 = DeterministicEmbeddingGenerator.Generate("collision deductible $500");
        var v2 = DeterministicEmbeddingGenerator.Generate("collision deductible $500");

        DeterministicEmbeddingGenerator.IsValidVector(v1).Should().BeTrue();
        v1.Should().HaveCount(768);
        v1.Should().Equal(v2);

        DeterministicEmbeddingGenerator.IsValidVector(null).Should().BeFalse();
        DeterministicEmbeddingGenerator.IsValidVector(new float[128]).Should().BeFalse();

        var withNaN = DeterministicEmbeddingGenerator.Generate("test");
        withNaN[10] = float.NaN;
        DeterministicEmbeddingGenerator.IsValidVector(withNaN).Should().BeFalse();

        var withInf = DeterministicEmbeddingGenerator.Generate("test");
        withInf[42] = float.PositiveInfinity;
        DeterministicEmbeddingGenerator.IsValidVector(withInf).Should().BeFalse();
    }
}
