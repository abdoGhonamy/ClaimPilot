using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

using ClaimPilot.Application.Interfaces.AI;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Domain.Entities;
using ClaimPilot.Domain.Enums;
using ClaimPilot.Domain.Services;
using ClaimPilot.Infrastructure.Data;

namespace ClaimPilot.Infrastructure.Services.Documents;

public sealed class DocumentIngestionService(
    AppDbContext db, IPolicyRepository policies, IChunkRepository chunks,
    IEmbeddingProviderResolver providers, IEnumerable<IFileTextExtractor> extractors,
    IChunkingStrategy chunking, ILogger<DocumentIngestionService> logger,
    IAiPipelineContext? pipelineContext = null) : IDocumentIngestionService
{
    private sealed record Part(IngestedChunkPayload Text, string[] Hashes)
    {
        public StoredChunk? Existing { get; set; }
        public Dictionary<EmbeddingKey, float[]> Vectors { get; } = new();
        public bool Has(EmbeddingKey key) => Existing?.Embeddings.Contains(key) == true;
    }

    public Task<IngestionResult> IngestAsync(string policyNumber, int version, DateTime effectiveDate,
        string fileName, string contentType, Stream content, CancellationToken ct)
        => IngestAsync(policyNumber, version, effectiveDate, fileName, contentType, content,
            "system", Guid.NewGuid().ToString(), ct);

    public async Task<IngestionResult> IngestAsync(string policyNumber, int version, DateTime effectiveDate,
        string fileName, string contentType, Stream content, string actorId, string correlationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var batchId = Guid.NewGuid();
        using var providerRun = pipelineContext?.BeginRun(batchId.ToString(), correlationId);
        var result = new IngestionResult
        {
            BatchId = batchId, DocumentReference = fileName, Status = DocumentStatus.Failed, CorrelationId = correlationId
        };
        policyNumber = policyNumber?.Trim() ?? "";
        if (policyNumber.Length is 0 or > 64 || version < 0 || effectiveDate == default ||
            content is not { CanRead: true } || (content.CanSeek && content.Position >= content.Length))
            return result with { Error = "Invalid policy, version, effective date or empty file." };
        effectiveDate = effectiveDate.Kind == DateTimeKind.Local ? effectiveDate.ToUniversalTime()
            : DateTime.SpecifyKind(effectiveDate, DateTimeKind.Utc);

        IngestedChunkPayload[] payloads;
        try
        {
            var extractor = extractors.FirstOrDefault(e => e.Supports(contentType, fileName));
            if (extractor is null) return result with { Error = "Unsupported document type." };
            var raw = await extractor.ExtractAsync(content, fileName, ct);
            ct.ThrowIfCancellationRequested();
            var document = new ExtractedDocument(Clean(raw.FullText),
                raw.Sections.Select(s => s with { Text = Clean(s.Text) }).ToList());
            payloads = chunking.Chunk(document).Where(x => !string.IsNullOrWhiteSpace(x.Content)).ToArray();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Extraction failed for ingestion {BatchId}", batchId);
            return result with { Error = "Could not extract text from the uploaded document." };
        }
        ct.ThrowIfCancellationRequested();
        if (payloads.Length == 0)
            return result with { Error = "No extractable text was found in the uploaded document." };
        if (payloads.Any(p => p.Section.Length > 256 || p.Clause.Length > 256))
            return result with { Error = "A section or clause exceeds 256 characters." };

        var parts = payloads.Select(p => new Part(p, PolicyContentHasher.GetLookupCandidates(
            policyNumber, version, p.Section, p.Clause, p.Content))).DistinctBy(p => p.Hashes[0]).ToArray();
        var candidates = parts.SelectMany(p => p.Hashes).Distinct().ToArray();
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var policy = await policies.GetByPolicyNumberAsync(policyNumber, ct);
            var versions = policy is null ? Array.Empty<PolicyVersion>() : await policies.GetVersionsAsync(policy.Id, ct);
            var current = versions.SingleOrDefault(v => v.Version == version);
            if (current is not null && current.EffectiveDate != effectiveDate)
                logger.LogWarning("Preserving effective date {Date} for existing version {VersionId}",
                    current.EffectiveDate, current.Id);

            var existing = current is null ? new Dictionary<string, StoredChunk>()
                : (await chunks.GetByVersionAndHashesAsync(current.Id, candidates, ct)).ToDictionary(c => c.ContentHash);
            foreach (var part in parts)
            {
                // Content-only seed hashes are ambiguous across clauses.
                part.Existing = part.Hashes.Select(existing.GetValueOrDefault).FirstOrDefault(c =>
                    c != null && c.Section == part.Text.Section && c.Clause == part.Text.Clause && c.Content == part.Text.Content);
            }
            if (attempt == 1) await PrepareVectorsAsync(parts, ct);
            ct.ThrowIfCancellationRequested();

            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (policy is null)
                {
                    policy = new Policy { Id = Guid.NewGuid(), PolicyNumber = policyNumber, Name = policyNumber, ProductLine = "Unknown" };
                    db.Policies.Add(policy);
                }
                if (current is null)
                {
                    current = new PolicyVersion
                    {
                        Id = Guid.NewGuid(), PolicyId = policy.Id, Version = version, EffectiveDate = effectiveDate,
                        SupersedesVersionId = versions
                            .Where(v => v.Version < version && v.Status is PolicyVersionStatus.Active or PolicyVersionStatus.Superseded)
                            .MaxBy(v => v.Version)?.Id
                    };
                    db.PolicyVersions.Add(current);
                }

                var created = StageChunks(current.Id, parts);
                var skipped = payloads.Length - created;
                db.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(), EntityType = "PolicyVersion", EntityId = current.Id, Action = "Ingested",
                    ActorId = actorId, CorrelationId = correlationId, RunId = batchId.ToString(),
                    After = JsonSerializer.Serialize(new { policyNumber, version, created, skipped })
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                return result with { Status = DocumentStatus.Completed, ChunksCreated = created, ChunksSkipped = skipped };
            }
            catch (DbUpdateException ex) when (attempt < 3 && IsUploadRace(ex.InnerException))
            {
                // Disposing the uncommitted transaction rolled back the whole attempt.
                db.ChangeTracker.Clear();
                logger.LogInformation("Reloading concurrent ingestion winner for batch {BatchId}", batchId);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    private async Task PrepareVectorsAsync(Part[] parts, CancellationToken ct)
    {
        if (pipelineContext?.IsDeterministic != true)
        {
            foreach (var pipeline in new[] { AiPipeline.Ollama, AiPipeline.Gemini })
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var provider = providers.Get(pipeline);
                    var key = new EmbeddingKey(provider.ProviderName, provider.ModelName);
                    var pending = parts.Where(p => !p.Has(key)).ToArray();
                    if (pending.Length == 0) continue;
                    var texts = pending.Select(p => $"{p.Text.Section} {p.Text.Clause}\n{p.Text.Content}").ToArray();
                    var batch = await provider.EmbedBatchAsync(texts, ct);
                    if (batch.Length != pending.Length || batch.Any(r => r.Provider != key.Provider ||
                        r.Model != key.Model || r.Vector.Length != 768 || !r.Vector.All(float.IsFinite)))
                        throw new InvalidDataException("Invalid embedding batch.");
                    for (var i = 0; i < batch.Length; ++i) pending[i].Vectors.Add(key, batch[i].Vector);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "{Provider} embeddings deferred until replay", pipeline);
                }
            }
        }
        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            if (part.Existing?.Embeddings.Any(k => k.Provider == "ollama") == true ||
                part.Vectors.Keys.Any(k => k.Provider == "ollama")) continue;
            part.Vectors.Add(new EmbeddingKey("ollama", DeterministicEmbeddingGenerator.Model),
                DeterministicEmbeddingGenerator.Generate(part.Text.Content));
        }
    }

    private int StageChunks(Guid versionId, Part[] parts)
    {
        var created = 0;
        foreach (var part in parts)
        {
            var chunkId = part.Existing?.Id ?? Guid.NewGuid();
            if (part.Existing is null)
            {
                var p = part.Text;
                db.PolicyChunks.Add(new PolicyChunk
                {
                    Id = chunkId, PolicyVersionId = versionId, Section = p.Section, Clause = p.Clause,
                    Content = p.Content, Page = p.Page, ContentHash = part.Hashes[0],
                    TokenCount = (int)Math.Ceiling(p.Content.Length / 4d),
                    Embedding = part.Vectors.FirstOrDefault(pair => pair.Key.Provider == "ollama").Value
                });
                created++;
            }
            foreach (var (key, vector) in part.Vectors)
            {
                if (part.Has(key) || (key.Model == DeterministicEmbeddingGenerator.Model &&
                    part.Existing?.Embeddings.Any(k => k.Provider == "ollama") == true)) continue;
                db.PolicyChunkEmbeddings.Add(new PolicyChunkEmbedding
                {
                    Id = Guid.NewGuid(), PolicyChunkId = chunkId, Provider = key.Provider, Model = key.Model, Vector = vector
                });
            }
        }
        return created;
    }

    private static bool IsUploadRace(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException
                {
                    SqlState: PostgresErrorCodes.UniqueViolation,
                    ConstraintName: "AK_Policies_PolicyNumber" or "IX_Policies_PolicyNumber" or
                        "IX_PolicyVersions_PolicyId_Version" or "IX_PolicyChunks_PolicyVersionId_ContentHash" or
                        "IX_PolicyChunkEmbeddings_PolicyChunkId_Provider_Model"
                })
                return true;
        }
        return false;
    }

    private static string Clean(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n')
        .Replace('\t', ' ').Replace('\u00a0', ' ');
}
