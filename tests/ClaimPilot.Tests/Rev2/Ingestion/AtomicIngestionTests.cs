using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pgvector.EntityFrameworkCore;
using Pgvector.Npgsql;

using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;
using ClaimPilot.Infrastructure.Data;
using ClaimPilot.Infrastructure.Repositories;
using ClaimPilot.Infrastructure.Services;
using ClaimPilot.Infrastructure.Services.Documents;

namespace ClaimPilot.Tests.Rev2.Ingestion;

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAIMPILOT_TEST_DB")))
            Skip = "Requires a disposable CLAIMPILOT_TEST_DB with pgvector.";
    }
}

internal sealed class TestDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    public TestDatabase()
    {
        var builder = new NpgsqlDataSourceBuilder(Environment.GetEnvironmentVariable("CLAIMPILOT_TEST_DB")!);
        builder.UseVector();
        source = builder.Build();
    }

    public AppDbContext Open(params IInterceptor[] interceptors) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(source, o => o.UseVector())
            .AddInterceptors(interceptors).Options);

    public async Task Migrate()
    {
        await using var db = Open();
        await db.Database.MigrateAsync();
    }
    public ValueTask DisposeAsync() => source.DisposeAsync();
}

internal sealed class TestProviders : IEmbeddingProviderResolver
{
    public bool Offline { get; set; }
    public bool Invalid { get; set; }
    public int Calls;
    public Func<Task>? Rendezvous;
    public IEmbeddingProvider Get(AiPipeline pipeline) => new Provider(this, pipeline);

    private sealed class Provider(TestProviders owner, AiPipeline pipeline) : IEmbeddingProvider
    {
        public string ProviderName => pipeline.ToString().ToLowerInvariant();
        public string ModelName => pipeline == AiPipeline.Ollama ? "nomic-embed-text" : "gemini-test";
        public event UsageRecordedHandler? UsageRecorded { add { } remove { } }
        public Task<EmbeddingResult> EmbedAsync(string text, CancellationToken ct) => throw new NotSupportedException();
        public async Task<EmbeddingResult[]> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct)
        {
            Interlocked.Increment(ref owner.Calls);
            if (owner.Offline) throw new HttpRequestException("unavailable");
            if (pipeline == AiPipeline.Ollama && owner.Rendezvous != null) await owner.Rendezvous();
            if (owner.Invalid && pipeline == AiPipeline.Gemini) return [];
            return texts.Select(t => new EmbeddingResult(
                Enumerable.Repeat(owner.Invalid ? float.NaN : .5f, 768).ToArray(), 1, ModelName, ProviderName)).ToArray();
        }
    }
}

internal sealed class TestExtractor : IFileTextExtractor
{
    public bool Supports(string contentType, string fileName) => fileName == "test.md";
    public async Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct)
    {
        using var reader = new StreamReader(content, leaveOpen: true);
        var text = await reader.ReadToEndAsync(ct);
        if (text == "fail") throw new InvalidDataException("internal parser details");
        return new ExtractedDocument(text, [new ExtractedSection("", "", 2, text)]);
    }
}

[Collection("Rev2 Postgres"), Trait("Category", "Postgres")]
public sealed class AtomicIngestionTests
{
    private readonly string number = $"REV2-{Guid.NewGuid():N}";
    private readonly TestProviders providers = new();
    private const string Wording = "# Perils\nFlood\tand\u00a0fire.";
    private Task<IngestionResult> Upload(AppDbContext db, string text = Wording, int version = 0, CancellationToken ct = default)
        => new DocumentIngestionService(db, new PolicyRepository(db), new ChunkRepository(db), providers,
            [new TestExtractor()], new StructuralChunkingStrategy(), NullLogger<DocumentIngestionService>.Instance)
            .IngestAsync(" " + number + " ", version, new DateTime(2021 + version, 1, 1), "test.md", "text/markdown",
                new MemoryStream(Encoding.UTF8.GetBytes(text)), "reviewer", number, ct);

    [PostgresFact]
    public async Task VersionScopedReplayBackfillsOnlyMissingModelsAndLinksPreviousVersion()
    {
        await using var server = new TestDatabase();
        await server.Migrate();
        providers.Offline = true;
        await using (var db = server.Open())
        {
            var result = await Upload(db, Wording + "\r" + Wording);
            Assert.Equal((1, 1), (result.ChunksCreated, result.ChunksSkipped));
        }
        providers.Offline = false;
        for (var i = 0; i < 2; i++)
        {
            await using var db = server.Open();
            var replay = await Upload(db);
            Assert.Equal((0, 1), (replay.ChunksCreated, replay.ChunksSkipped));
        }
        Assert.Equal(4, providers.Calls);
        await using (var db = server.Open())
        {
            Assert.Equal(1, (await Upload(db, "# Special\nNew wording.")).ChunksCreated);
            Assert.Equal(1, (await Upload(db, version: 1)).ChunksCreated);
            Assert.Equal(DocumentStatus.Failed, (await Upload(db, "fail", 2)).Status);
        }
        await using var check = server.Open();
        var versions = await check.PolicyVersions.Include(v => v.Chunks).ThenInclude(c => c.Embeddings)
            .Where(v => v.Policy.PolicyNumber == number).OrderBy(v => v.Version).ToListAsync();
        Assert.Equal(2, versions.Count);
        Assert.Equal(versions[0].Id, versions[1].SupersedesVersionId);
        Assert.Equal(2, versions[0].Chunks.Count);
        var first = versions[0].Chunks.Single(c => c.Section == "Perils");
        Assert.Equal("Flood and fire.", first.Content);
        Assert.Equal(4, first.TokenCount);
        Assert.Equal(first.ContentHash, Assert.Single(versions[1].Chunks).ContentHash);
        Assert.Equal(3, first.Embeddings.Count);
        Assert.Contains(first.Embeddings, e => e.Model == DeterministicEmbeddingGenerator.Model && e.Vector.Length == 768);
        Assert.Equal(5, await check.AuditLogs.CountAsync(a => a.ActorId == "reviewer" && a.CorrelationId == number && a.Action == "Ingested"));
    }

    [PostgresFact]
    public async Task RecognizesLegacyHashesAndDeduplicatesDetachedStructuredItems()
    {
        await using var server = new TestDatabase();
        await server.Migrate();
        await using (var db = server.Open())
        {
            await Upload(db, Wording + "\n# Storms\nWind.");
            var policy = await db.Policies.SingleAsync(p => p.PolicyNumber == number);
            var version = await db.PolicyVersions.SingleAsync(v => v.PolicyId == policy.Id);
            foreach (var chunk in await db.PolicyChunks.Where(c => c.PolicyVersionId == version.Id).ToListAsync())
                chunk.ContentHash = PolicyContentHasher.GetLookupCandidates(number, 0, chunk.Section, chunk.Clause,
                    chunk.Content)[chunk.Section == "Storms" ? 1 : 2];
            await db.SaveChangesAsync();
        }
        await using (var db = server.Open())
        {
            var result = await Upload(db, Wording + "\n# Storms\nWind.\n# Other\nFlood and fire.");
            Assert.Equal((1, 2), (result.ChunksCreated, result.ChunksSkipped));
        }
        await using var check = server.Open();
        var repo = new PolicyRepository(check);
        var parent = (await repo.GetByPolicyNumberAsync(number, default))!;
        var detached = (await repo.GetVersionAsync(parent.Id, 0, default))!;
        var codes = new[] { " Limit ", "limit" };
        var seeded = await repo.SeedStructuredDataAsync(detached.Id,
            codes.Select(c => new CoverageItem { PolicyVersion = detached, Code = c, Name = c }),
            codes.Select(c => new Exclusion { PolicyVersion = detached, Code = c, Name = c, Description = c }), default);
        Assert.Equal(new ClaimPilot.Application.Interfaces.Repositories.StructuredSeedResult(1, 1, 1, 1), seeded);
        Assert.Equal("Limit", Assert.Single(await repo.GetCoverageItemsAsync(detached.Id, default)).Code);
        Assert.Single(await repo.GetExclusionsAsync(detached.Id, default));
        await repo.AddVersionAsync(new PolicyVersion { Policy = parent, Version = 1, EffectiveDate = DateTime.UtcNow }, default);
        await new ChunkRepository(check).AddAsync(new PolicyChunk
        {
            PolicyVersion = detached, Section = "Extra", Clause = "New", Content = "New", ContentHash = new string('c', 64)
        }, default);
        Assert.Equal(4, (await repo.GetChunksAsync(detached.Id, default)).Count);
    }

    private sealed class FailAfterSave(CancellationTokenSource? cancel) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Assert.NotNull(eventData.Context!.Database.CurrentTransaction);
            cancel?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("simulated post-save fault");
        }
    }

    [PostgresFact]
    public async Task AllPrecommitFailuresLeaveNoGraphOrAuditAndRetryWorks()
    {
        await using var server = new TestDatabase();
        await server.Migrate();
        await using (var db = server.Open())
        {
            foreach (var bad in new[] { "", "  ", "fail" })
            {
                var result = await Upload(db, bad);
                Assert.Equal(DocumentStatus.Failed, result.Status);
                Assert.DoesNotContain("internal", result.Error);
            }
        }
        using var cts = new CancellationTokenSource();
        await using (var db = server.Open(new FailAfterSave(null)))
            await Assert.ThrowsAsync<InvalidOperationException>(() => Upload(db));
        await using (var db = server.Open(new FailAfterSave(cts)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Upload(db, ct: cts.Token));
        await using var check = server.Open();
        Assert.False(await check.Policies.AnyAsync(p => p.PolicyNumber == number));
        Assert.False(await check.AuditLogs.AnyAsync(a => a.CorrelationId == number));
        providers.Invalid = true;
        Assert.Equal(1, (await Upload(check)).ChunksCreated);
        Assert.Equal(DeterministicEmbeddingGenerator.Model, (await check.PolicyChunkEmbeddings
            .SingleAsync(e => e.PolicyChunk.PolicyVersion.Policy.PolicyNumber == number)).Model);
    }

    [PostgresFact]
    public async Task SimultaneousIndependentUploadsReconcileWithoutCallingProvidersAgain()
    {
        await using var server = new TestDatabase();
        await server.Migrate();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remaining = 2;
        providers.Rendezvous = () =>
        {
            if (Interlocked.Decrement(ref remaining) == 0) ready.TrySetResult();
            return ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        };
        await using var first = server.Open();
        await using var second = server.Open();
        var results = await Task.WhenAll(Upload(first), Upload(second));
        Assert.True(ready.Task.IsCompletedSuccessfully);
        Assert.All(results, r => Assert.Equal(DocumentStatus.Completed, r.Status));
        Assert.Equal(1, results.Sum(r => r.ChunksCreated));
        Assert.Equal(1, results.Sum(r => r.ChunksSkipped));
        Assert.Equal(4, providers.Calls);
        await using var check = server.Open();
        var policy = await check.Policies.Include(p => p.Versions).ThenInclude(v => v.Chunks)
            .ThenInclude(c => c.Embeddings).SingleAsync(p => p.PolicyNumber == number);
        Assert.Equal(2, Assert.Single(Assert.Single(policy.Versions).Chunks).Embeddings.Count);
        Assert.Equal(2, await check.AuditLogs.CountAsync(a => a.CorrelationId == number));
    }

    [PostgresFact]
    public async Task IngestSkipsRetiredAndDraftPredecessorsWhenLinkingSupersedesVersion()
    {
        await using var server = new TestDatabase();
        await server.Migrate();
        providers.Offline = true;
        await using (var db = server.Open())
        {
            Assert.Equal(1, (await Upload(db, version: 0)).ChunksCreated);
            var policy = await db.Policies.SingleAsync(p => p.PolicyNumber == number);
            db.PolicyVersions.AddRange(
                new PolicyVersion
                {
                    PolicyId = policy.Id, Version = 1, EffectiveDate = new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Status = PolicyVersionStatus.Retired
                },
                new PolicyVersion
                {
                    PolicyId = policy.Id, Version = 2, EffectiveDate = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Status = PolicyVersionStatus.Draft
                });
            await db.SaveChangesAsync();
            Assert.Equal(1, (await Upload(db, version: 3)).ChunksCreated);
        }

        await using var check = server.Open();
        var versions = await check.PolicyVersions
            .Where(v => v.Policy.PolicyNumber == number)
            .OrderBy(v => v.Version)
            .ToListAsync();
        var v0 = versions.Single(v => v.Version == 0);
        var v3 = versions.Single(v => v.Version == 3);
        Assert.Equal(v0.Id, v3.SupersedesVersionId);
    }
}
