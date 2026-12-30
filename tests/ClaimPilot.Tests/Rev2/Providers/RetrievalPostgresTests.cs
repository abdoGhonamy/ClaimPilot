using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Pgvector.EntityFrameworkCore;
using Pgvector.Npgsql;

using ClaimPilot.Application.Interfaces.Retrieval;
using ClaimPilot.Application.Services;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Exceptions;
using ClaimPilot.Infrastructure.Data;
using ClaimPilot.Infrastructure.Repositories;
using ClaimPilot.Infrastructure.Services;

namespace ClaimPilot.Tests.Rev2.Providers;

[Collection("Rev2 Postgres")]
public sealed class RetrievalPostgresTests
{
    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAIMPILOT_TEST_DB")))
                Skip = "Requires a disposable CLAIMPILOT_TEST_DB with pgvector.";
        }
    }

    [PostgresFact, Trait("Category", "Postgres")]
    public async Task SearchUsesOnlyPinnedRowsAndSkipsIncompatibleIndexes()
    {
        var builder = new NpgsqlDataSourceBuilder(Environment.GetEnvironmentVariable("CLAIMPILOT_TEST_DB")!);
        builder.UseVector();
        await using var source = builder.Build();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(source, o => o.UseVector()).Options;
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var policy = new Policy { PolicyNumber = $"REV2-{Guid.NewGuid():N}", ProductLine = "Test", Name = "Test" };
        PolicyVersion Add(int version, string provider, string model)
        {
            var v = new PolicyVersion
            {
                Policy = policy, Version = version, EffectiveDate = new DateTime(2020 + version, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            };
            var chunk = new PolicyChunk
            {
                PolicyVersion = v, Content = $"Flood evidence {version}", Section = "Events", Clause = "C.1",
                ContentHash = new string('a', 64)
            };
            db.PolicyChunkEmbeddings.Add(new PolicyChunkEmbedding
            {
                PolicyChunk = chunk, Provider = provider, Model = model, Vector = Enumerable.Repeat(0.25f, 768).ToArray()
            });
            return v;
        }
        var a = Add(1, "gemini", "g-model");
        var b = Add(2, "ollama", "o-model");
        var c = Add(3, "gemini", "outdated");
        var d = Add(4, "ollama", "deterministic-local-fallback");
        Add(5, "gemini", "g-model").Status = PolicyVersionStatus.Draft;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var rig = new ProviderRig(store: new UsageRepository(db));
        await rig.Forwarder.StartAsync(default);
        var manual = new FakeUsageTracker();
        var service = new RetrievalService(db, rig.Embeddings, rig.Pipeline, new PolicyRepository(db),
            manual, NullLogger<RetrievalService>.Instance);
        foreach (var version in new[] { a, b, c, d })
        {
            var result = await service.RetrieveAsync(new RetrievalQuery
            {
                PolicyId = policy.Id, PolicyVersionId = version.Id, Question = "flood"
            }, default);
            var hit = Assert.Single(result.Chunks);
            Assert.Equal(version.Version, hit.Version);
            Assert.Equal($"Flood evidence {version.Version}", hit.Text);
            Assert.Equal(version.Version <= 2 ? 1 : -1, hit.DenseRank);
            Assert.Equal(1, hit.KeywordRank);
        }

        Assert.Equal(new[] { "gemini", "ollama" }, rig.Records.Select(x => x.Provider));
        var latest = await service.AskAsync("flood", policy.PolicyNumber, null, default);
        Assert.Equal(4, Assert.Single(latest.Citations).Version);
        Assert.True((await service.AskAsync("earthquake", policy.PolicyNumber, null, default)).Refused);
        await Assert.ThrowsAsync<PolicyVersionNotFoundException>(() =>
            service.AskAsync("flood", policy.PolicyNumber, DateTime.UnixEpoch, default));
        Assert.Equal(2, rig.Calls.Count);

        // Same wording, disjoint model evidence. No matching keywords can
        // accidentally make the wrong provider's excerpt appear grounded.
        var stored = await db.PolicyVersions.SingleAsync(v => v.Id == a.Id);
        var local = new PolicyChunk
        {
            PolicyVersion = stored, Content = "Fire evidence from local index", Section = "Limits",
            Clause = "C.1", ContentHash = new string('b', 64)
        };
        db.PolicyChunkEmbeddings.Add(new PolicyChunkEmbedding
        {
            PolicyChunk = local, Provider = "ollama", Model = "o-model", Vector = Enumerable.Repeat(0.25f, 768).ToArray()
        });
        await db.SaveChangesAsync();
        rig.Respond = (leaf, body) => leaf == nameof(GeminiLLMProvider)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
            : ProviderRig.Success(leaf, body);
        var ask = new AskService(service, rig.Chat, new PolicyRepository(db), new FakeTraceService(), manual,
            rig.Pipeline, NullLogger<AskService>.Instance);
        var answer = await ask.AskAsync("lightning", policy.PolicyNumber, a.EffectiveDate, default);
        Assert.False(answer.Refused);
        Assert.Equal(local.Id.ToString(), Assert.Single(answer.Citations).ChunkId);
        Assert.Equal(new[] { "gemini", "gemini", "ollama", "ollama" },
            rig.Records.Where(x => x.RunId == answer.RunId).Select(x => x.Provider));
        var prompt = Assert.Single(rig.Calls, c => c.Leaf == nameof(OllamaLLMProvider)).Body;
        Assert.Contains("Fire evidence from local index", prompt);
        Assert.DoesNotContain("Flood evidence", prompt);
        Assert.Empty(manual.Records);
        var usage = await db.UsageRecords.AsNoTracking().Where(u => u.RunId == answer.RunId).ToListAsync();
        Assert.Equal(4, usage.Count);
        Assert.Equal(2, usage.Count(u => u.Scope == "embedding"));
        Assert.Contains(usage, u => u.Provider == "ollama" && u.Scope == "llm" && u.TotalTokens == 8);
        await tx.RollbackAsync();
    }
}
