using System.Text.Json;

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;
using ClaimPilot.Infrastructure.Repositories;
using ClaimPilot.Infrastructure.Services;

namespace ClaimPilot.Tests.Rev2.Ingestion;

[Trait("Category", "Postgres")]
public sealed class PostgresIngestionPersistenceTests : IClassFixture<PostgresIngestionTestFixture>
{
    private readonly PostgresIngestionTestFixture _fixture;

    public PostgresIngestionPersistenceTests(PostgresIngestionTestFixture fixture)
        => _fixture = fixture;

    private static string UniquePolicy(string prefix)
        => $"{prefix}-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";

    [Fact]
    public async Task NewPolicy_Version0AndVersion1_PersistsAtomicallyWithPredecessorAndAudit()
    {
        var policyNumber = UniquePolicy("NEWPOL");
        var ollama = new StubEmbeddingProvider("ollama", "nomic-embed-text", 0.1f);
        var gemini = new StubEmbeddingProvider("gemini", "gemini-embedding-2", 0.2f);
        var resolver = new StubEmbeddingProviderResolver(ollama, gemini);

        var markdownV0 = "# Declarations\nPolicy covers sudden accidental collision.\n# Deductible\nFlat deductible\tof\u00A0$500 applies.";
        var localDateV0 = new DateTime(2024, 1, 10, 9, 0, 0, DateTimeKind.Local);
        var expectedUtcV0 = localDateV0.ToUniversalTime();

        // 1. Ingest brand-new policy at version 0
        IngestionResult resV0;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            resV0 = await svc.IngestAsync(
                $"  {policyNumber}  ", 0, localDateV0, "v0.md", "text/markdown",
                TestStreamHelper.Utf8Stream(markdownV0), "adjuster-1", "corr-v0", CancellationToken.None);
        }

        resV0.Status.Should().Be(DocumentStatus.Completed);
        resV0.ChunksCreated.Should().Be(2);
        resV0.ChunksSkipped.Should().Be(0);
        resV0.PolicyId.Should().NotBeNull();
        resV0.PolicyVersionId.Should().NotBeNull();

        // 2. Ingest version 1 on the SAME existing policy using an independent context
        var markdownV1 = "# Limits of Liability\nMaximum payable is $10,000 per occurrence.";
        var dateOnlyV1 = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Unspecified);

        IngestionResult resV1;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            resV1 = await svc.IngestAsync(
                policyNumber, 1, dateOnlyV1, "v1.md", "text/markdown",
                TestStreamHelper.Utf8Stream(markdownV1), "supervisor-1", "corr-v1", CancellationToken.None);
        }

        resV1.Status.Should().Be(DocumentStatus.Completed);
        resV1.ChunksCreated.Should().Be(1);
        resV1.ChunksSkipped.Should().Be(0);
        resV1.PolicyId.Should().Be(resV0.PolicyId);

        // 3. Verify everything from a completely fresh AppDbContext
        await using var verifyDb = _fixture.CreateDbContext();
        var policy = await verifyDb.Policies
            .Include(p => p.Versions).ThenInclude(v => v.Chunks).ThenInclude(c => c.Embeddings)
            .SingleAsync(p => p.PolicyNumber == policyNumber);

        policy.Versions.Should().HaveCount(2);
        var v0 = policy.Versions.Single(v => v.Version == 0);
        var v1 = policy.Versions.Single(v => v.Version == 1);

        v0.EffectiveDate.Should().Be(expectedUtcV0);
        v0.SupersedesVersionId.Should().BeNull();
        v1.EffectiveDate.Should().Be(new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        v1.SupersedesVersionId.Should().Be(v0.Id);

        v0.Chunks.Should().HaveCount(2);
        var deductibleChunk = v0.Chunks.Single(c => c.Section == "Deductible");
        deductibleChunk.Content.Should().Contain("Flat deductible of $500 applies.");
        deductibleChunk.TokenCount.Should().Be((int)Math.Ceiling(deductibleChunk.Content.Length / 4d));
        deductibleChunk.ContentHash.Should().Be(
            PolicyContentHasher.ComputeCanonical(deductibleChunk.Section, deductibleChunk.Clause, deductibleChunk.Content));
        deductibleChunk.Embedding.Should().HaveCount(768);
        deductibleChunk.Embeddings.Should().HaveCount(2);
        deductibleChunk.Embeddings.Select(e => (e.Provider, e.Model)).Should().BeEquivalentTo(new[]
        {
            ("ollama", "nomic-embed-text"),
            ("gemini", "gemini-embedding-2")
        });

        v1.Chunks.Should().ContainSingle();
        v1.Chunks.Single().Embeddings.Should().HaveCount(2);

        var audits = await verifyDb.AuditLogs
            .Where(a => a.EntityType == "PolicyVersion" && a.Action == "Ingested" &&
                        (a.EntityId == v0.Id || a.EntityId == v1.Id))
            .ToListAsync();
        audits.Should().HaveCount(2);
        audits.Should().ContainSingle(a => a.EntityId == v0.Id && a.ActorId == "adjuster-1" && a.CorrelationId == "corr-v0");
        audits.Should().ContainSingle(a => a.EntityId == v1.Id && a.ActorId == "supervisor-1" && a.CorrelationId == "corr-v1");
    }

    [Fact]
    public async Task ExistingVersion_AddsNewChunk_PreservesStoredEffectiveDate_AndFlagsConflict()
    {
        var policyNumber = UniquePolicy("EXISTVER");
        var resolver = new StubEmbeddingProviderResolver(
            new StubEmbeddingProvider("ollama", "nomic-embed-text"),
            StubEmbeddingProvider.Failing("gemini", "gemini-embedding-2"));

        var storedDate = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var conflictingDate = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            var first = await svc.IngestAsync(
                policyNumber, 1, storedDate, "part1.md", "text/markdown",
                TestStreamHelper.Utf8Stream("# Exclusions\nFlood damage is excluded."), CancellationToken.None);
            first.ChunksCreated.Should().Be(1);
        }

        // Upload part 2 to the SAME version with a conflicting effective date and 1 existing + 1 new chunk
        IngestionResult second;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            var combined = "# Exclusions\nFlood damage is excluded.\n# Conditions\nReport losses within 30 days.";
            second = await svc.IngestAsync(
                policyNumber, 1, conflictingDate, "part2.md", "text/markdown",
                TestStreamHelper.Utf8Stream(combined), CancellationToken.None);
        }

        second.Status.Should().Be(DocumentStatus.Completed);
        second.ChunksCreated.Should().Be(1);
        second.ChunksSkipped.Should().Be(1);
        second.ConflictingEffectiveDate.Should().BeTrue();

        await using var verifyDb = _fixture.CreateDbContext();
        var ver = await verifyDb.PolicyVersions
            .Include(v => v.Chunks)
            .SingleAsync(v => v.Policy.PolicyNumber == policyNumber && v.Version == 1);

        ver.EffectiveDate.Should().Be(storedDate, "stored effective date must be preserved on conflict");
        ver.Chunks.Should().HaveCount(2);
    }

    [Fact]
    public async Task InUploadDuplicates_AreDeduplicated_WhileDistinctClausesWithSameContentRemainDistinct()
    {
        var policyNumber = UniquePolicy("DUPCLAUSE");
        var resolver = new StubEmbeddingProviderResolver(
            new StubEmbeddingProvider("ollama", "nomic-embed-text"),
            StubEmbeddingProvider.Failing("gemini", "gemini-embedding-2"));

        const string boilerplate = "Written notice must be delivered within thirty days.";
        var chunker = new StubPayloadChunkingStrategy(
            new IngestedChunkPayload { Section = "Conditions", Clause = "Clause A", Page = 1, Content = boilerplate },
            new IngestedChunkPayload { Section = "Conditions", Clause = "Clause A", Page = 1, Content = boilerplate }, // exact in-upload dup
            new IngestedChunkPayload { Section = "Conditions", Clause = "Clause B", Page = 2, Content = boilerplate }  // distinct clause!
        );

        IngestionResult result;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver, chunking: chunker);
            result = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 1, 1), "dups.md", "text/markdown",
                TestStreamHelper.Utf8Stream("placeholder"), CancellationToken.None);
        }

        result.Status.Should().Be(DocumentStatus.Completed);
        result.ChunksCreated.Should().Be(2);
        result.ChunksSkipped.Should().Be(1);

        await using var verifyDb = _fixture.CreateDbContext();
        var chunks = await verifyDb.PolicyChunks
            .Where(c => c.PolicyVersion.Policy.PolicyNumber == policyNumber)
            .OrderBy(c => c.Clause)
            .ToListAsync();

        chunks.Should().HaveCount(2);
        chunks.Select(c => c.Clause).Should().Equal("Clause A", "Clause B");
    }

    [Fact]
    public async Task SeededReplay_RecognizesLegacySeedAndLegacyIngestionHashes_PreservesRows_AndBackfillsMissingProvider()
    {
        var policyNumber = UniquePolicy("LEGACY");
        const string seedContent = "A flat deductible of $500 applies to every collision claim.";
        const string legacyIngestContent = "Racing events and speed contests are excluded.";
        const string distinctClauseContent = seedContent; // same text under a distinct clause

        var legacySeedHash = PolicyContentHasher.ComputeLegacySeed(seedContent);
        var legacyIngestHash = PolicyContentHasher.ComputeLegacyIngestion(
            policyNumber, 1, "Exclusions", "Racing Exclusion", legacyIngestContent);

        Guid versionId;
        Guid seedChunkId;
        Guid legacyIngestChunkId;

        // Pre-populate historical rows using an independent context
        await using (var seedDb = _fixture.CreateDbContext())
        {
            var policyId = Guid.NewGuid();
            versionId = Guid.NewGuid();
            seedChunkId = Guid.NewGuid();
            legacyIngestChunkId = Guid.NewGuid();

            seedDb.Policies.Add(new Policy
            {
                Id = policyId,
                PolicyNumber = policyNumber,
                ProductLine = "AUTO",
                Name = "Legacy Auto"
            });
            seedDb.PolicyVersions.Add(new PolicyVersion
            {
                Id = versionId,
                PolicyId = policyId,
                Version = 1,
                EffectiveDate = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            });

            var fallbackVec1 = DeterministicEmbeddingGenerator.Generate(seedContent);
            var fallbackVec2 = DeterministicEmbeddingGenerator.Generate(legacyIngestContent);

            seedDb.PolicyChunks.AddRange(
                new PolicyChunk
                {
                    Id = seedChunkId,
                    PolicyVersionId = versionId,
                    Section = "Deductible",
                    Clause = "Collision Deductible",
                    Page = 6,
                    Content = seedContent,
                    ContentHash = legacySeedHash,
                    Embedding = fallbackVec1,
                    TokenCount = 15
                },
                new PolicyChunk
                {
                    Id = legacyIngestChunkId,
                    PolicyVersionId = versionId,
                    Section = "Exclusions",
                    Clause = "Racing Exclusion",
                    Page = 8,
                    Content = legacyIngestContent,
                    ContentHash = legacyIngestHash,
                    Embedding = fallbackVec2,
                    TokenCount = 12
                });

            seedDb.PolicyChunkEmbeddings.AddRange(
                new PolicyChunkEmbedding
                {
                    Id = Guid.NewGuid(),
                    PolicyChunkId = seedChunkId,
                    Provider = DeterministicEmbeddingGenerator.FallbackProviderName,
                    Model = DeterministicEmbeddingGenerator.FallbackModelName,
                    Vector = fallbackVec1
                },
                new PolicyChunkEmbedding
                {
                    Id = Guid.NewGuid(),
                    PolicyChunkId = legacyIngestChunkId,
                    Provider = DeterministicEmbeddingGenerator.FallbackProviderName,
                    Model = DeterministicEmbeddingGenerator.FallbackModelName,
                    Vector = fallbackVec2
                });

            await seedDb.SaveChangesAsync();
        }

        // Replay the 2 historical chunks PLUS a distinct clause with identical text to seedContent
        var ollama = new StubEmbeddingProvider("ollama", "nomic-embed-text", 0.3f);
        var gemini = new StubEmbeddingProvider("gemini", "gemini-embedding-2", 0.4f);
        var resolver = new StubEmbeddingProviderResolver(ollama, gemini);

        var chunker = new StubPayloadChunkingStrategy(
            new IngestedChunkPayload { Section = "Deductible", Clause = "Collision Deductible", Page = 6, Content = seedContent },
            new IngestedChunkPayload { Section = "Exclusions", Clause = "Racing Exclusion", Page = 8, Content = legacyIngestContent },
            new IngestedChunkPayload { Section = "Deductible", Clause = "Comprehensive Deductible", Page = 6, Content = distinctClauseContent }
        );

        IngestionResult replay;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver, chunking: chunker);
            replay = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                "legacy-replay.md", "text/markdown",
                TestStreamHelper.Utf8Stream("placeholder"), CancellationToken.None);
        }

        replay.Status.Should().Be(DocumentStatus.Completed);
        replay.ChunksCreated.Should().Be(1, "only the distinct Comprehensive Deductible clause should be inserted");
        replay.ChunksSkipped.Should().Be(2, "both legacy seed and legacy ingestion chunks must be recognized and skipped");
        replay.EmbeddingsBackfilled.Should().Be(4, "2 real providers (ollama + gemini) backfilled onto each of the 2 historical chunks");

        await using var verifyDb = _fixture.CreateDbContext();
        var storedChunks = await verifyDb.PolicyChunks
            .Include(c => c.Embeddings)
            .Where(c => c.PolicyVersionId == versionId)
            .ToListAsync();

        storedChunks.Should().HaveCount(3);
        var storedSeedChunk = storedChunks.Single(c => c.Id == seedChunkId);
        storedSeedChunk.ContentHash.Should().Be(legacySeedHash, "historical row hash must be preserved");
        storedSeedChunk.Embeddings.Select(e => (e.Provider, e.Model)).Should().BeEquivalentTo(new[]
        {
            ("ollama", "deterministic-local-fallback"),
            ("ollama", "nomic-embed-text"),
            ("gemini", "gemini-embedding-2")
        });

        var storedLegacyIngestChunk = storedChunks.Single(c => c.Id == legacyIngestChunkId);
        storedLegacyIngestChunk.ContentHash.Should().Be(legacyIngestHash, "historical row hash must be preserved");
        storedLegacyIngestChunk.Embeddings.Should().HaveCount(3);
    }

    [Fact]
    public async Task ProviderReturningLater_UsesDeterministicFallbackOffline_BackfillsOnReplay_AndSkipsHttpWhenComplete()
    {
        var policyNumber = UniquePolicy("BACKFILL");
        var md = "# Covered Perils\nFire, lightning, and explosion are covered perils.";

        // Attempt 1: both providers offline -> persists with deterministic-local-fallback
        var offlineResolver = new StubEmbeddingProviderResolver(
            StubEmbeddingProvider.Failing("ollama", "nomic-embed-text"),
            StubEmbeddingProvider.Failing("gemini", "gemini-embedding-2"));

        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, offlineResolver);
            var r1 = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 2, 1), "perils.md", "text/markdown",
                TestStreamHelper.Utf8Stream(md), CancellationToken.None);

            r1.Status.Should().Be(DocumentStatus.Completed);
            r1.ChunksCreated.Should().Be(1);
            r1.ChunksSkipped.Should().Be(0);
        }

        await using (var check1 = _fixture.CreateDbContext())
        {
            var embs = await check1.PolicyChunkEmbeddings
                .Where(e => e.PolicyChunk.PolicyVersion.Policy.PolicyNumber == policyNumber)
                .ToListAsync();
            embs.Should().ContainSingle(e => e.Provider == "ollama" && e.Model == "deterministic-local-fallback");
        }

        // Attempt 2: both real providers come online -> replay skips chunk and backfills both real embeddings
        var ollamaOnline = new StubEmbeddingProvider("ollama", "nomic-embed-text", 0.5f);
        var geminiOnline = new StubEmbeddingProvider("gemini", "gemini-embedding-2", 0.6f);
        var onlineResolver = new StubEmbeddingProviderResolver(ollamaOnline, geminiOnline);

        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, onlineResolver);
            var r2 = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 2, 1), "perils.md", "text/markdown",
                TestStreamHelper.Utf8Stream(md), CancellationToken.None);

            r2.Status.Should().Be(DocumentStatus.Completed);
            r2.ChunksCreated.Should().Be(0);
            r2.ChunksSkipped.Should().Be(1);
            r2.EmbeddingsBackfilled.Should().Be(2);
            ollamaOnline.BatchCalls.Should().Be(1);
            geminiOnline.BatchCalls.Should().Be(1);
        }

        // Attempt 3: replay again when both providers are already present -> ZERO HTTP calls!
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, onlineResolver);
            var r3 = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 2, 1), "perils.md", "text/markdown",
                TestStreamHelper.Utf8Stream(md), CancellationToken.None);

            r3.Status.Should().Be(DocumentStatus.Completed);
            r3.ChunksCreated.Should().Be(0);
            r3.ChunksSkipped.Should().Be(1);
            r3.EmbeddingsBackfilled.Should().Be(0);
            ollamaOnline.BatchCalls.Should().Be(1, "no HTTP call when real ollama embedding already exists");
            geminiOnline.BatchCalls.Should().Be(1, "no HTTP call when real gemini embedding already exists");
        }

        // Also test Deterministic configuration mode explicitly skips external providers
        var detPolicy = UniquePolicy("DETMODE");
        var shouldNotBeCalled = new StubEmbeddingProvider("ollama", "nomic-embed-text")
        {
            BatchHandler = (_, _) => throw new InvalidOperationException("Must not call external provider in Deterministic mode")
        };
        var detConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AI:Provider"] = "Deterministic" })
            .Build();

        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(
                db,
                new StubEmbeddingProviderResolver(shouldNotBeCalled, shouldNotBeCalled),
                configuration: detConfig);
            var rDet = await svc.IngestAsync(
                detPolicy, 1, new DateTime(2025, 2, 1), "det.md", "text/markdown",
                TestStreamHelper.Utf8Stream(md), CancellationToken.None);
            rDet.Status.Should().Be(DocumentStatus.Completed);
            rDet.ChunksCreated.Should().Be(1);
            shouldNotBeCalled.BatchCalls.Should().Be(0);
        }
    }

    [Fact]
    public async Task EmptyInput_AndZeroExtractedChunks_FailBeforeAnyPolicyWrites()
    {
        var policyEmpty = UniquePolicy("EMPTY");
        var policyBlankChunks = UniquePolicy("ZEROCHUNK");
        var resolver = new StubEmbeddingProviderResolver(
            new StubEmbeddingProvider("ollama", "nomic-embed-text"),
            new StubEmbeddingProvider("gemini", "gemini-embedding-2"));

        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);

            var rEmpty = await svc.IngestAsync(
                policyEmpty, 1, new DateTime(2025, 1, 1), "empty.md", "text/markdown",
                new MemoryStream(Array.Empty<byte>()), CancellationToken.None);
            rEmpty.Status.Should().Be(DocumentStatus.Failed);
            rEmpty.FailureKind.Should().Be(IngestionFailureKind.InvalidInput);

            var rBlank = await svc.IngestAsync(
                policyBlankChunks, 1, new DateTime(2025, 1, 1), "blank.md", "text/markdown",
                TestStreamHelper.Utf8Stream("   \r\n\t\u00A0  \n"), CancellationToken.None);
            rBlank.Status.Should().Be(DocumentStatus.Failed);
            rBlank.FailureKind.Should().Be(IngestionFailureKind.UnextractableDocument);
        }

        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Policies.AnyAsync(p => p.PolicyNumber == policyEmpty || p.PolicyNumber == policyBlankChunks))
            .Should().BeFalse("zero-chunk or empty inputs must leave zero policy rows");
        (await verifyDb.AuditLogs.AnyAsync(a =>
                a.After != null && (a.After.Contains(policyEmpty) || a.After.Contains(policyBlankChunks))))
            .Should().BeFalse();
    }

    [Fact]
    public async Task CancellationDuringEmbedding_PropagatesAndLeavesDatabaseUntouched()
    {
        var policyNumber = UniquePolicy("CANCEL");
        using var cts = new CancellationTokenSource();

        var cancellingOllama = new StubEmbeddingProvider("ollama", "nomic-embed-text")
        {
            BatchHandler = (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Unreachable");
            }
        };
        var resolver = new StubEmbeddingProviderResolver(
            cancellingOllama,
            new StubEmbeddingProvider("gemini", "gemini-embedding-2"));

        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            var act = () => svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 1, 1), "cancel.md", "text/markdown",
                TestStreamHelper.Utf8Stream("# Conditions\nCancellation test text."), cts.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Policies.AnyAsync(p => p.PolicyNumber == policyNumber)).Should().BeFalse();
    }

    [Fact]
    public async Task FailureDuringFinalWrite_RollsBackEntireTransactionAtomically()
    {
        var policyNumber = UniquePolicy("ROLLBACK");
        var resolver = new StubEmbeddingProviderResolver(
            new StubEmbeddingProvider("ollama", "nomic-embed-text"),
            new StubEmbeddingProvider("gemini", "gemini-embedding-2"));

        var interceptor = new ThrowingSaveChangesInterceptor(
            () => new InvalidOperationException("Simulated database write outage during commit."));

        await using (var db = _fixture.CreateDbContext(interceptor))
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            var act = () => svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 1, 1), "rollback.md", "text/markdown",
                TestStreamHelper.Utf8Stream("# Insuring Agreement\nCoverage wording for rollback verification."),
                "adjuster", "corr-rollback", CancellationToken.None);

            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Simulated database write outage*");
        }

        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Policies.AnyAsync(p => p.PolicyNumber == policyNumber)).Should().BeFalse();
        (await verifyDb.PolicyVersions.AnyAsync(v => v.Policy.PolicyNumber == policyNumber)).Should().BeFalse();
        (await verifyDb.PolicyChunks.AnyAsync(c => c.PolicyVersion.Policy.PolicyNumber == policyNumber)).Should().BeFalse();
        (await verifyDb.AuditLogs.AnyAsync(a => a.CorrelationId == "corr-rollback")).Should().BeFalse();
    }

    [Fact]
    public async Task TwoSynchronizedConcurrentUploads_SucceedWithoutDuplicatesOrRepeatedHttpCalls()
    {
        var policyNumber = UniquePolicy("CONCUR");
        var md = "# Declarations\nConcurrent upload policy text.\n# Exclusions\nWar and nuclear hazard are excluded.";
        var effectiveDate = new DateTime(2025, 9, 1, 0, 0, 0, DateTimeKind.Utc);

        using var barrier = new Barrier(2);

        var ollama1 = new StubEmbeddingProvider("ollama", "nomic-embed-text", 0.7f);
        var gemini1 = new StubEmbeddingProvider("gemini", "gemini-embedding-2", 0.8f);
        var ollama2 = new StubEmbeddingProvider("ollama", "nomic-embed-text", 0.7f);
        var gemini2 = new StubEmbeddingProvider("gemini", "gemini-embedding-2", 0.8f);

        async Task<IngestionResult> RunOneAsync(
            StubEmbeddingProvider ollama,
            StubEmbeddingProvider gemini,
            string correlationId)
        {
            var syncInterceptor = new SynchronizedFirstSaveInterceptor(barrier);
            await using var db = _fixture.CreateDbContext(syncInterceptor);
            var svc = _fixture.CreateIngestionService(db, new StubEmbeddingProviderResolver(ollama, gemini));
            return await svc.IngestAsync(
                policyNumber, 1, effectiveDate, "concurrent.md", "text/markdown",
                TestStreamHelper.Utf8Stream(md), "adjuster", correlationId, CancellationToken.None);
        }

        var task1 = Task.Run(() => RunOneAsync(ollama1, gemini1, "corr-c1"));
        var task2 = Task.Run(() => RunOneAsync(ollama2, gemini2, "corr-c2"));

        var results = await Task.WhenAll(task1, task2);

        results.Should().OnlyContain(r => r.Status == DocumentStatus.Completed);
        results.Select(r => r.ChunksCreated).OrderBy(x => x).Should().Equal(0, 2);
        results.Select(r => r.ChunksSkipped).OrderBy(x => x).Should().Equal(0, 2);
        results.Select(r => r.PolicyId).Distinct().Should().ContainSingle();
        results.Select(r => r.PolicyVersionId).Distinct().Should().ContainSingle();

        // Zero repeated HTTP embedding calls inside DB retry!
        ollama1.BatchCalls.Should().Be(1);
        gemini1.BatchCalls.Should().Be(1);
        ollama2.BatchCalls.Should().Be(1);
        gemini2.BatchCalls.Should().Be(1);

        await using var verifyDb = _fixture.CreateDbContext();
        var policies = await verifyDb.Policies
            .Include(p => p.Versions).ThenInclude(v => v.Chunks).ThenInclude(c => c.Embeddings)
            .Where(p => p.PolicyNumber == policyNumber)
            .ToListAsync();

        policies.Should().ContainSingle();
        var version = policies[0].Versions.Should().ContainSingle().Subject;
        version.Chunks.Should().HaveCount(2);
        foreach (var chunk in version.Chunks)
        {
            chunk.Embeddings.Should().HaveCount(2);
        }

        var audits = await verifyDb.AuditLogs
            .Where(a => a.EntityType == "PolicyVersion" && a.EntityId == version.Id && a.Action == "Ingested")
            .ToListAsync();
        audits.Should().HaveCount(2);

        var createdCounts = audits
            .Select(a => JsonDocument.Parse(a.After!).RootElement.GetProperty("chunksCreated").GetInt32())
            .OrderBy(x => x)
            .ToList();
        createdCounts.Should().Equal(0, 2);
    }

    [Fact]
    public async Task SeedStructuredData_DeduplicatesWithinBatchAndAgainstDb_AndHandlesDetachedPolicyVersion()
    {
        var policyNumber = UniquePolicy("STRUCT");
        var resolver = new StubEmbeddingProviderResolver(
            new StubEmbeddingProvider("ollama", "nomic-embed-text"),
            StubEmbeddingProvider.Failing("gemini", "gemini-embedding-2"));

        Guid versionId;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, resolver);
            var ingested = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 1, 1), "struct.md", "text/markdown",
                TestStreamHelper.Utf8Stream("# Limits of Liability\nLimit is $5,000."), CancellationToken.None);
            versionId = ingested.PolicyVersionId!.Value;
        }

        // Load detached PolicyVersion via AsNoTracking() and attach it (simulating base PoliciesController!)
        await using (var db = _fixture.CreateDbContext())
        {
            var repo = new PolicyRepository(db);
            var detachedPolicy = (await repo.GetByPolicyNumberAsync(policyNumber, CancellationToken.None))!;
            var detachedVersion = (await repo.GetVersionAsync(detachedPolicy.Id, 1, CancellationToken.None))!;

            var firstSeed = await repo.SeedStructuredDataAsync(
                detachedVersion.Id,
                new[]
                {
                    new CoverageItem { PolicyVersion = detachedVersion, Code = " LIMIT ", Name = "Limit", Type = CoverageType.Limit, Amount = 5_000m },
                    new CoverageItem { PolicyVersion = detachedVersion, Code = "limit", Name = "Duplicate Limit", Type = CoverageType.Limit, Amount = 9_999m },
                    new CoverageItem { PolicyVersion = detachedVersion, Code = "DEDUCTIBLE", Name = "Deductible", Type = CoverageType.Deductible, Amount = 500m }
                },
                new[]
                {
                    new Exclusion { PolicyVersion = detachedVersion, Code = " EX-14 ", Name = "Racing", Description = "Racing excluded." },
                    new Exclusion { PolicyVersion = detachedVersion, Code = "ex-14", Name = "Racing Dup", Description = "Duplicate racing." }
                },
                CancellationToken.None);

            firstSeed.CoverageItemsInserted.Should().Be(2);
            firstSeed.CoverageItemsSkipped.Should().Be(1);
            firstSeed.ExclusionsInserted.Should().Be(1);
            firstSeed.ExclusionsSkipped.Should().Be(1);
        }

        // Replay via a fresh context: all existing codes skipped
        await using (var db = _fixture.CreateDbContext())
        {
            var repo = new PolicyRepository(db);
            var replaySeed = await repo.SeedStructuredDataAsync(
                versionId,
                new[]
                {
                    new CoverageItem { PolicyVersionId = versionId, PolicyVersion = null!, Code = "limit", Name = "Limit", Type = CoverageType.Limit, Amount = 5_000m }
                },
                new[]
                {
                    new Exclusion { PolicyVersionId = versionId, PolicyVersion = null!, Code = "EX-14", Name = "Racing", Description = "Racing excluded." }
                },
                CancellationToken.None);

            replaySeed.CoverageItemsInserted.Should().Be(0);
            replaySeed.CoverageItemsSkipped.Should().Be(1);
            replaySeed.ExclusionsInserted.Should().Be(0);
            replaySeed.ExclusionsSkipped.Should().Be(1);
        }

        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.CoverageItems.CountAsync(c => c.PolicyVersionId == versionId)).Should().Be(2);
        (await verifyDb.Exclusions.CountAsync(e => e.PolicyVersionId == versionId)).Should().Be(1);
        (await verifyDb.PolicyVersions.CountAsync(v => v.Id == versionId)).Should().Be(1);
    }

    [Fact]
    public async Task ReadOnlyDiagnosticSql_ReportsSuspectVersionsWithIndependentCounts_AndNeverDeletesData()
    {
        var orphanPolicy = UniquePolicy("DIAG-ORPHAN");
        var missingCoveragePolicy = UniquePolicy("DIAG-NOCOV");
        var completePolicy = UniquePolicy("DIAG-OK");

        await using (var db = _fixture.CreateDbContext())
        {
            // 1. Orphaned empty version (0 chunks, 0 coverage, 0 exclusions)
            var p1 = new Policy { Id = Guid.NewGuid(), PolicyNumber = orphanPolicy, ProductLine = "Unknown", Name = orphanPolicy };
            var v1 = new PolicyVersion { Id = Guid.NewGuid(), PolicyId = p1.Id, Version = 1, EffectiveDate = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

            // 2. Searchable version missing structured coverage (2 chunks, 2 embeddings, 0 coverage, 3 exclusions)
            var p2 = new Policy { Id = Guid.NewGuid(), PolicyNumber = missingCoveragePolicy, ProductLine = "AUTO", Name = missingCoveragePolicy };
            var v2 = new PolicyVersion { Id = Guid.NewGuid(), PolicyId = p2.Id, Version = 1, EffectiveDate = new DateTime(2025, 2, 1, 0, 0, 0, DateTimeKind.Utc) };
            var c2a = new PolicyChunk { Id = Guid.NewGuid(), PolicyVersionId = v2.Id, Section = "S1", Clause = "C1", Content = "Text 1", ContentHash = PolicyContentHasher.ComputeCanonical("S1", "C1", "Text 1") };
            var c2b = new PolicyChunk { Id = Guid.NewGuid(), PolicyVersionId = v2.Id, Section = "S2", Clause = "C2", Content = "Text 2", ContentHash = PolicyContentHasher.ComputeCanonical("S2", "C2", "Text 2") };
            var e2a = new PolicyChunkEmbedding { Id = Guid.NewGuid(), PolicyChunkId = c2a.Id, Provider = "ollama", Model = "nomic-embed-text", Vector = DeterministicEmbeddingGenerator.Generate("Text 1") };
            var e2b = new PolicyChunkEmbedding { Id = Guid.NewGuid(), PolicyChunkId = c2b.Id, Provider = "ollama", Model = "nomic-embed-text", Vector = DeterministicEmbeddingGenerator.Generate("Text 2") };
            var ex2 = Enumerable.Range(1, 3).Select(i => new Exclusion
            {
                Id = Guid.NewGuid(),
                PolicyVersionId = v2.Id,
                Code = $"EX-{i}",
                Name = $"Exclusion {i}",
                Description = $"Exclusion {i} description."
            }).ToList();

            // 3. Complete healthy version (2 chunks, 2 embeddings, 2 active coverage, 2 exclusions) -> should NOT be listed!
            var p3 = new Policy { Id = Guid.NewGuid(), PolicyNumber = completePolicy, ProductLine = "HOME", Name = completePolicy };
            var v3 = new PolicyVersion { Id = Guid.NewGuid(), PolicyId = p3.Id, Version = 1, EffectiveDate = new DateTime(2025, 3, 1, 0, 0, 0, DateTimeKind.Utc) };
            var c3a = new PolicyChunk { Id = Guid.NewGuid(), PolicyVersionId = v3.Id, Section = "S1", Clause = "C1", Content = "Home 1", ContentHash = PolicyContentHasher.ComputeCanonical("S1", "C1", "Home 1") };
            var c3b = new PolicyChunk { Id = Guid.NewGuid(), PolicyVersionId = v3.Id, Section = "S2", Clause = "C2", Content = "Home 2", ContentHash = PolicyContentHasher.ComputeCanonical("S2", "C2", "Home 2") };
            var e3a = new PolicyChunkEmbedding { Id = Guid.NewGuid(), PolicyChunkId = c3a.Id, Provider = "ollama", Model = "nomic-embed-text", Vector = DeterministicEmbeddingGenerator.Generate("Home 1") };
            var e3b = new PolicyChunkEmbedding { Id = Guid.NewGuid(), PolicyChunkId = c3b.Id, Provider = "ollama", Model = "nomic-embed-text", Vector = DeterministicEmbeddingGenerator.Generate("Home 2") };
            var cov3 = new[]
            {
                new CoverageItem { Id = Guid.NewGuid(), PolicyVersionId = v3.Id, Code = "LIMIT", Name = "Limit", Type = CoverageType.Limit, Amount = 100_000m, IsActive = true },
                new CoverageItem { Id = Guid.NewGuid(), PolicyVersionId = v3.Id, Code = "DEDUCTIBLE", Name = "Deductible", Type = CoverageType.Deductible, Amount = 1_000m, IsActive = true }
            };

            db.Policies.AddRange(p1, p2, p3);
            db.PolicyVersions.AddRange(v1, v2, v3);
            db.PolicyChunks.AddRange(c2a, c2b, c3a, c3b);
            db.PolicyChunkEmbeddings.AddRange(e2a, e2b, e3a, e3b);
            db.Exclusions.AddRange(ex2);
            db.CoverageItems.AddRange(cov3);
            await db.SaveChangesAsync();
        }

        var sqlPath = FindRepoFile("scripts", "diagnose-orphan-policy-versions.sql");
        var sql = await File.ReadAllTextAsync(sqlPath);
        sql.ToUpperInvariant().Should().NotContain("DELETE ").And.NotContain("UPDATE ").And.NotContain("DROP ");

        var rows = new List<(string PolicyNumber, int Version, long ChunkCount, long CoverageCount, long ExclusionCount, string Status)>();
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows.Add((
                    reader.GetString(reader.GetOrdinal("policy_number")),
                    reader.GetInt32(reader.GetOrdinal("version")),
                    reader.GetInt64(reader.GetOrdinal("chunk_count")),
                    reader.GetInt64(reader.GetOrdinal("coverage_count")),
                    reader.GetInt64(reader.GetOrdinal("exclusion_count")),
                    reader.GetString(reader.GetOrdinal("diagnostic_status"))));
            }
        }

        rows.Should().Contain(r =>
            r.PolicyNumber == orphanPolicy && r.Version == 1 &&
            r.ChunkCount == 0 && r.CoverageCount == 0 && r.ExclusionCount == 0 &&
            r.Status == "orphaned_empty_version");

        // Independent counts verified: 2 chunks and 3 exclusions (NOT 6 from Cartesian join!)
        rows.Should().Contain(r =>
            r.PolicyNumber == missingCoveragePolicy && r.Version == 1 &&
            r.ChunkCount == 2 && r.CoverageCount == 0 && r.ExclusionCount == 3 &&
            r.Status == "missing_structured_coverage");

        rows.Should().NotContain(r => r.PolicyNumber == completePolicy);

        // Confirm read-only: orphaned version was NOT deleted
        await using var verifyDb = _fixture.CreateDbContext();
        (await verifyDb.Policies.AnyAsync(p => p.PolicyNumber == orphanPolicy)).Should().BeTrue();
    }

    [Fact]
    public async Task InvalidAndMisalignedEmbeddingBatch_FallsBackSafelyWithoutCorruptVectors()
    {
        var policyNumber = UniquePolicy("BADVEC");
        var md = "# Declarations\nFirst section text.\n# Exclusions\nSecond section text.";

        // Ollama returns misaligned batch (1 result for 2 texts); Gemini returns NaN vector
        var misalignedOllama = new StubEmbeddingProvider("ollama", "nomic-embed-text")
        {
            BatchHandler = (texts, ct) => Task.FromResult(new[]
            {
                new ClaimPilot.Application.Interfaces.AI.EmbeddingResult(
                    DeterministicEmbeddingGenerator.Generate(texts[0]), 5, "nomic-embed-text", "ollama")
            })
        };
        var nanGemini = new StubEmbeddingProvider("gemini", "gemini-embedding-2")
        {
            BatchHandler = (texts, ct) =>
            {
                var bad = DeterministicEmbeddingGenerator.Generate("bad");
                bad[0] = float.NaN;
                return Task.FromResult(texts.Select(_ =>
                    new ClaimPilot.Application.Interfaces.AI.EmbeddingResult(bad, 5, "gemini-embedding-2", "gemini")).ToArray());
            }
        };

        IngestionResult result;
        await using (var db = _fixture.CreateDbContext())
        {
            var svc = _fixture.CreateIngestionService(db, new StubEmbeddingProviderResolver(misalignedOllama, nanGemini));
            result = await svc.IngestAsync(
                policyNumber, 1, new DateTime(2025, 4, 1), "badvec.md", "text/markdown",
                TestStreamHelper.Utf8Stream(md), CancellationToken.None);
        }

        result.Status.Should().Be(DocumentStatus.Completed);
        result.ChunksCreated.Should().Be(2);

        await using var verifyDb = _fixture.CreateDbContext();
        var embeddings = await verifyDb.PolicyChunkEmbeddings
            .Where(e => e.PolicyChunk.PolicyVersion.Policy.PolicyNumber == policyNumber)
            .ToListAsync();

        embeddings.Should().HaveCount(2);
        embeddings.Should().OnlyContain(e =>
            e.Provider == DeterministicEmbeddingGenerator.FallbackProviderName &&
            e.Model == DeterministicEmbeddingGenerator.FallbackModelName &&
            DeterministicEmbeddingGenerator.IsValidVector(e.Vector));
    }

    private static string FindRepoFile(params string[] relativeSegments)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(new[] { dir.FullName }.Concat(relativeSegments).ToArray());
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Could not locate {Path.Combine(relativeSegments)} from {AppContext.BaseDirectory}.");
    }
}
