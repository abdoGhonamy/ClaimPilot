using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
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

/// <summary>
/// Atomic, idempotent document ingestion pipeline:
/// validate → extract → normalize whitespace → structural chunk → deduplicate →
/// prepare embeddings outside DB tx → single-transaction save with concurrency retry.
/// </summary>
public sealed class DocumentIngestionService : IDocumentIngestionService
{
    private const int MaxPolicyNumberLength = 64;
    private const int MaxSectionOrClauseLength = 256;
    private const int MaxCommitAttempts = 3;

    private static readonly HashSet<string> RecognizedUniqueConstraints = new(StringComparer.OrdinalIgnoreCase)
    {
        "PK_Policies",
        "AK_Policies_PolicyNumber",
        "IX_Policies_PolicyNumber",
        "PK_PolicyVersions",
        "IX_PolicyVersions_PolicyId_Version",
        "PK_PolicyChunks",
        "IX_PolicyChunks_PolicyVersionId_ContentHash",
        "IX_PolicyChunks_ContentHash",
        "PK_PolicyChunkEmbeddings",
        "IX_PolicyChunkEmbeddings_PolicyChunkId_Provider_Model"
    };

    private static readonly HashSet<string> RecognizedIngestionTables = new(StringComparer.OrdinalIgnoreCase)
    {
        "Policies",
        "PolicyVersions",
        "PolicyChunks",
        "PolicyChunkEmbeddings"
    };

    private readonly AppDbContext _db;
    private readonly IPolicyRepository _policies;
    private readonly IChunkRepository _chunks;
    private readonly IEmbeddingProviderResolver _embeddingProviders;
    private readonly IFileTextExtractor[] _extractors;
    private readonly IChunkingStrategy _chunking;
    private readonly ILogger<DocumentIngestionService> _logger;
    private readonly IConfiguration? _configuration;

    public DocumentIngestionService(
        AppDbContext db,
        IPolicyRepository policies,
        IChunkRepository chunks,
        IEmbeddingProviderResolver embeddingProviders,
        IEnumerable<IFileTextExtractor> extractors,
        IChunkingStrategy chunking,
        ILogger<DocumentIngestionService> logger,
        IConfiguration? configuration = null)
    {
        _db = db;
        _policies = policies;
        _chunks = chunks;
        _embeddingProviders = embeddingProviders;
        _extractors = extractors.ToArray();
        _chunking = chunking;
        _logger = logger;
        _configuration = configuration;
    }

    public Task<IngestionResult> IngestAsync(
        string policyNumber,
        int version,
        DateTime effectiveDate,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken ct)
        => IngestAsync(policyNumber, version, effectiveDate, fileName, contentType, content,
            actorId: null, correlationId: null, ct);

    public async Task<IngestionResult> IngestAsync(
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
        ct.ThrowIfCancellationRequested();

        var resolvedCorrelationId = string.IsNullOrWhiteSpace(correlationId)
            ? Guid.NewGuid().ToString("N")
            : correlationId.Trim();
        var resolvedActorId = string.IsNullOrWhiteSpace(actorId) ? "system" : actorId.Trim();
        var safeFileName = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());
        var trimmedPolicyNumber = policyNumber?.Trim() ?? string.Empty;

        // 1. Validate request inputs before any extraction or database work.
        if (trimmedPolicyNumber.Length == 0 || trimmedPolicyNumber.Length > MaxPolicyNumberLength)
        {
            return Failure(safeFileName, IngestionFailureKind.InvalidInput,
                "Policy number must be between 1 and 64 characters.", resolvedCorrelationId);
        }

        if (version < 0)
        {
            return Failure(safeFileName, IngestionFailureKind.InvalidInput,
                "Wording version must be 0 or greater.", resolvedCorrelationId);
        }

        if (effectiveDate == default)
        {
            return Failure(safeFileName, IngestionFailureKind.InvalidInput,
                "A valid effective date is required.", resolvedCorrelationId);
        }

        if (string.IsNullOrWhiteSpace(safeFileName))
        {
            return Failure(string.Empty, IngestionFailureKind.InvalidInput,
                "A file name is required.", resolvedCorrelationId);
        }

        if (content is null)
        {
            return Failure(safeFileName, IngestionFailureKind.InvalidInput,
                "A non-empty file is required.", resolvedCorrelationId);
        }

        var normalizedEffectiveDate = NormalizeEffectiveDate(effectiveDate);

        // Buffer non-seekable streams once so empty inputs are rejected cleanly as 400
        // and archive/PDF extractors can safely seek.
        MemoryStream? bufferedCopy = null;
        Stream workingStream = content;
        try
        {
            if (content.CanSeek)
            {
                if (content.Length == 0)
                {
                    return Failure(safeFileName, IngestionFailureKind.InvalidInput,
                        "The uploaded file is empty.", resolvedCorrelationId);
                }

                if (content.Position != 0)
                    content.Position = 0;
            }
            else
            {
                bufferedCopy = new MemoryStream();
                await content.CopyToAsync(bufferedCopy, ct);
                if (bufferedCopy.Length == 0)
                {
                    return Failure(safeFileName, IngestionFailureKind.InvalidInput,
                        "The uploaded file is empty.", resolvedCorrelationId);
                }

                bufferedCopy.Position = 0;
                workingStream = bufferedCopy;
            }

            var extractor = _extractors.FirstOrDefault(e => e.Supports(contentType ?? string.Empty, safeFileName));
            if (extractor is null)
            {
                return Failure(safeFileName, IngestionFailureKind.UnsupportedFileType,
                    $"Unsupported file type: {contentType}", resolvedCorrelationId);
            }

            // 2. Extract, normalize whitespace without joining words, and chunk in memory.
            ExtractedDocument extracted;
            try
            {
                extracted = await extractor.ExtractAsync(workingStream, safeFileName, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Text extraction failed for {File} (CorrelationId={CorrelationId})",
                    safeFileName, resolvedCorrelationId);
                return Failure(safeFileName, IngestionFailureKind.UnextractableDocument,
                    "Could not extract text from the uploaded document.", resolvedCorrelationId);
            }

            ct.ThrowIfCancellationRequested();

            var cleanedFullText = Clean(extracted.FullText);
            var cleanedSections = extracted.Sections
                .Select(s => new ExtractedSection(s.Title, s.Clause, s.Page, Clean(s.Text)))
                .ToList();

            var rawPayloads = _chunking.Chunk(new ExtractedDocument(cleanedFullText, cleanedSections));
            var (uniqueChunks, inUploadDuplicates) = PrepareAndDeduplicatePayloads(
                trimmedPolicyNumber, version, rawPayloads);

            if (uniqueChunks.Count == 0)
            {
                return Failure(safeFileName, IngestionFailureKind.UnextractableDocument,
                    "No extractable text was found in the uploaded document.", resolvedCorrelationId);
            }

            var allCandidateHashes = uniqueChunks
                .SelectMany(c => c.CandidateHashes)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            // 3. Pre-transaction read: inspect existing version & chunk/embedding tuples.
            var initialState = await LoadExistingStateAsync(
                trimmedPolicyNumber, version, allCandidateHashes, ct);

            // 4. Prepare all new and missing embeddings BEFORE opening any database transaction.
            //    Prepared vectors are reused across concurrency retries (no repeated HTTP calls).
            var preparedEmbeddings = await PrepareEmbeddingsAsync(
                trimmedPolicyNumber, version, uniqueChunks, initialState.ExistingChunks, ct);

            // 5. Commit once inside an explicit transaction with bounded retry on unique-key races.
            return await PersistAtomicallyAsync(
                trimmedPolicyNumber,
                version,
                normalizedEffectiveDate,
                safeFileName,
                resolvedActorId,
                resolvedCorrelationId,
                uniqueChunks,
                inUploadDuplicates,
                allCandidateHashes,
                initialState,
                preparedEmbeddings,
                ct);
        }
        finally
        {
            if (bufferedCopy is not null)
                await bufferedCopy.DisposeAsync();
        }
    }

    private async Task<LoadedVersionState> LoadExistingStateAsync(
        string policyNumber,
        int version,
        IReadOnlyCollection<string> candidateHashes,
        CancellationToken ct)
    {
        var existingPolicy = await _policies.GetByPolicyNumberAsync(policyNumber, ct);
        if (existingPolicy is null)
            return new LoadedVersionState(null, null, Array.Empty<PolicyVersion>(), Array.Empty<ExistingChunkSnapshot>());

        var existingVersions = await _policies.GetVersionsAsync(existingPolicy.Id, ct);
        var existingVersion = existingVersions.FirstOrDefault(v => v.Version == version);
        if (existingVersion is null)
            return new LoadedVersionState(existingPolicy, null, existingVersions, Array.Empty<ExistingChunkSnapshot>());

        var snapshots = await _chunks.GetExistingByVersionAndHashesAsync(existingVersion.Id, candidateHashes, ct);
        return new LoadedVersionState(existingPolicy, existingVersion, existingVersions, snapshots);
    }

    private async Task<PreparedEmbeddingSet[]> PrepareEmbeddingsAsync(
        string policyNumber,
        int version,
        IReadOnlyList<PreparedChunk> uniqueChunks,
        IReadOnlyList<ExistingChunkSnapshot> existingSnapshots,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var prepared = new PreparedEmbeddingSet[uniqueChunks.Count];
        for (var i = 0; i < prepared.Length; i++)
            prepared[i] = new PreparedEmbeddingSet();

        var initialMatches = MatchChunks(policyNumber, version, uniqueChunks, existingSnapshots);
        var deterministicOnly = string.Equals(
            _configuration?["AI:Provider"], "Deterministic", StringComparison.OrdinalIgnoreCase);

        if (deterministicOnly)
        {
            for (var i = 0; i < uniqueChunks.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                prepared[i].FallbackOllama = CreateFallbackVector(uniqueChunks[i].EmbeddingText);
            }

            return prepared;
        }

        // --- Ollama (real provider with normalized deterministic fallback) ---
        var ollamaProvider = _embeddingProviders.Get(AiPipeline.Ollama);
        var ollamaNeeded = new List<int>();
        for (var i = 0; i < uniqueChunks.Count; i++)
        {
            var match = initialMatches[i];
            if (match is null || !HasEmbeddingKey(match.EmbeddingKeys, ollamaProvider.ProviderName, ollamaProvider.ModelName))
                ollamaNeeded.Add(i);
        }

        if (ollamaNeeded.Count > 0)
        {
            var ollamaResults = await TryEmbedBatchAsync(ollamaProvider, ollamaNeeded, uniqueChunks, ct);
            if (ollamaResults is not null)
            {
                for (var k = 0; k < ollamaNeeded.Count; k++)
                    prepared[ollamaNeeded[k]].RealOllama = ollamaResults[k];
            }
            else
            {
                for (var k = 0; k < ollamaNeeded.Count; k++)
                {
                    var idx = ollamaNeeded[k];
                    prepared[idx].FallbackOllama = CreateFallbackVector(uniqueChunks[idx].EmbeddingText);
                }
            }
        }

        // --- Gemini (optional, provider-isolated) ---
        var geminiProvider = _embeddingProviders.Get(AiPipeline.Gemini);
        var geminiNeeded = new List<int>();
        for (var i = 0; i < uniqueChunks.Count; i++)
        {
            var match = initialMatches[i];
            if (match is null || !HasEmbeddingKey(match.EmbeddingKeys, geminiProvider.ProviderName, geminiProvider.ModelName))
                geminiNeeded.Add(i);
        }

        if (geminiNeeded.Count > 0)
        {
            var geminiResults = await TryEmbedBatchAsync(geminiProvider, geminiNeeded, uniqueChunks, ct);
            if (geminiResults is not null)
            {
                for (var k = 0; k < geminiNeeded.Count; k++)
                    prepared[geminiNeeded[k]].Gemini = geminiResults[k];
            }
        }

        return prepared;
    }

    private async Task<PreparedVector[]?> TryEmbedBatchAsync(
        IEmbeddingProvider provider,
        IReadOnlyList<int> chunkIndices,
        IReadOnlyList<PreparedChunk> uniqueChunks,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var texts = chunkIndices.Select(idx => uniqueChunks[idx].EmbeddingText).ToList();
        try
        {
            var results = await provider.EmbedBatchAsync(texts, ct);
            ct.ThrowIfCancellationRequested();

            if (results is null || results.Length != texts.Count)
            {
                _logger.LogWarning(
                    "Embedding provider {Provider}/{Model} returned misaligned batch ({Actual} vs expected {Expected}); deferring.",
                    provider.ProviderName, provider.ModelName, results?.Length ?? 0, texts.Count);
                return null;
            }

            var validated = new PreparedVector[results.Length];
            for (var i = 0; i < results.Length; i++)
            {
                var item = results[i];
                if (item is null || !DeterministicEmbeddingGenerator.IsValidVector(item.Vector))
                {
                    _logger.LogWarning(
                        "Embedding provider {Provider}/{Model} returned an invalid vector at index {Index} (expected {Dims} finite floats); deferring.",
                        provider.ProviderName, provider.ModelName, i, DeterministicEmbeddingGenerator.Dimensions);
                    return null;
                }

                var providerName = string.IsNullOrWhiteSpace(item.Provider) ? provider.ProviderName : item.Provider.Trim();
                var modelName = string.IsNullOrWhiteSpace(item.Model) ? provider.ModelName : item.Model.Trim();
                validated[i] = new PreparedVector(providerName, modelName, item.Vector);
            }

            return validated;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Embedding provider {Provider}/{Model} unavailable during ingestion; continuing with fallback/deferred embeddings.",
                provider.ProviderName, provider.ModelName);
            return null;
        }
    }

    private async Task<IngestionResult> PersistAtomicallyAsync(
        string policyNumber,
        int version,
        DateTime normalizedEffectiveDate,
        string safeFileName,
        string actorId,
        string correlationId,
        IReadOnlyList<PreparedChunk> uniqueChunks,
        int inUploadDuplicates,
        IReadOnlyCollection<string> allCandidateHashes,
        LoadedVersionState initialState,
        IReadOnlyList<PreparedEmbeddingSet> preparedEmbeddings,
        CancellationToken ct)
    {
        var state = initialState;

        for (var attempt = 1; attempt <= MaxCommitAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (attempt > 1)
            {
                state = await LoadExistingStateAsync(policyNumber, version, allCandidateHashes, ct);
            }

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                var batchId = Guid.NewGuid();
                Guid policyId;
                if (state.Policy is null)
                {
                    policyId = Guid.NewGuid();
                    _db.Policies.Add(new Policy
                    {
                        Id = policyId,
                        PolicyNumber = policyNumber,
                        ProductLine = "Unknown",
                        Name = policyNumber,
                        Status = PolicyStatus.Active,
                        CreatedAt = DateTime.UtcNow
                    });
                }
                else
                {
                    policyId = state.Policy.Id;
                }

                Guid policyVersionId;
                var conflictingEffectiveDate = false;
                DateTime storedEffectiveDate;

                if (state.Version is null)
                {
                    policyVersionId = Guid.NewGuid();
                    var predecessor = SelectPredecessor(state.AllVersions, version, normalizedEffectiveDate);
                    storedEffectiveDate = normalizedEffectiveDate;

                    _db.PolicyVersions.Add(new PolicyVersion
                    {
                        Id = policyVersionId,
                        PolicyId = policyId,
                        Policy = null!,
                        Version = version,
                        EffectiveDate = normalizedEffectiveDate,
                        SupersedesVersionId = predecessor?.Id,
                        Status = PolicyVersionStatus.Active
                    });
                }
                else
                {
                    policyVersionId = state.Version.Id;
                    storedEffectiveDate = NormalizeEffectiveDate(state.Version.EffectiveDate);
                    if (storedEffectiveDate != normalizedEffectiveDate)
                    {
                        conflictingEffectiveDate = true;
                        _logger.LogWarning(
                            "Conflicting effective date supplied for {PolicyNumber} v{Version}: stored {Stored:O}, incoming {Incoming:O}; preserving stored effective date.",
                            policyNumber, version, storedEffectiveDate, normalizedEffectiveDate);
                    }
                }

                var matches = MatchChunks(policyNumber, version, uniqueChunks, state.ExistingChunks);
                var chunksCreated = 0;
                var existingChunksSkipped = 0;
                var embeddingsBackfilled = 0;

                var stagedChunks = new List<PolicyChunk>();
                var stagedEmbeddings = new List<PolicyChunkEmbedding>();

                for (var i = 0; i < uniqueChunks.Count; i++)
                {
                    var payload = uniqueChunks[i];
                    var vectors = preparedEmbeddings[i];
                    var existing = matches[i];

                    if (existing is not null)
                    {
                        existingChunksSkipped++;
                        var addedKeys = new HashSet<(string Provider, string Model)>(EmbeddingKeyComparer.Instance);

                        // Backfill missing real provider/model embeddings onto the winning chunk ID.
                        if (vectors.RealOllama is { } realOllama &&
                            !HasEmbeddingKey(existing.EmbeddingKeys, realOllama.Provider, realOllama.Model) &&
                            addedKeys.Add((realOllama.Provider, realOllama.Model)))
                        {
                            stagedEmbeddings.Add(NewEmbeddingEntity(existing.ChunkId, realOllama));
                            embeddingsBackfilled++;
                        }

                        if (vectors.Gemini is { } gemini &&
                            !HasEmbeddingKey(existing.EmbeddingKeys, gemini.Provider, gemini.Model) &&
                            addedKeys.Add((gemini.Provider, gemini.Model)))
                        {
                            stagedEmbeddings.Add(NewEmbeddingEntity(existing.ChunkId, gemini));
                            embeddingsBackfilled++;
                        }

                        // Only backfill deterministic fallback if the historical chunk has zero embeddings.
                        if (existing.EmbeddingKeys.Count == 0 &&
                            addedKeys.Count == 0 &&
                            vectors.FallbackOllama is { } fallback &&
                            addedKeys.Add((fallback.Provider, fallback.Model)))
                        {
                            stagedEmbeddings.Add(NewEmbeddingEntity(existing.ChunkId, fallback));
                            embeddingsBackfilled++;
                        }

                        continue;
                    }

                    // New chunk: pre-generate ID, link via FK only, stage embeddings separately via FK.
                    var chunkId = Guid.NewGuid();
                    var primaryOllama = vectors.RealOllama ?? vectors.FallbackOllama
                        ?? CreateFallbackVector(payload.EmbeddingText);

                    stagedChunks.Add(new PolicyChunk
                    {
                        Id = chunkId,
                        PolicyVersionId = policyVersionId,
                        PolicyVersion = null!,
                        Content = payload.Content,
                        Section = payload.Section,
                        Clause = payload.Clause,
                        Page = payload.Page,
                        Embedding = primaryOllama.Vector,
                        ContentHash = payload.CanonicalHash,
                        TokenCount = payload.TokenCount,
                        CreatedAt = DateTime.UtcNow
                    });

                    var newChunkKeys = new HashSet<(string Provider, string Model)>(EmbeddingKeyComparer.Instance);
                    if (newChunkKeys.Add((primaryOllama.Provider, primaryOllama.Model)))
                        stagedEmbeddings.Add(NewEmbeddingEntity(chunkId, primaryOllama));

                    if (vectors.Gemini is { } newGemini &&
                        newChunkKeys.Add((newGemini.Provider, newGemini.Model)))
                    {
                        stagedEmbeddings.Add(NewEmbeddingEntity(chunkId, newGemini));
                    }

                    chunksCreated++;
                }

                if (stagedChunks.Count > 0)
                    _db.PolicyChunks.AddRange(stagedChunks);

                if (stagedEmbeddings.Count > 0)
                    _db.PolicyChunkEmbeddings.AddRange(stagedEmbeddings);

                var totalSkipped = inUploadDuplicates + existingChunksSkipped;

                _db.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    EntityType = "PolicyVersion",
                    EntityId = policyVersionId,
                    Action = "Ingested",
                    ActorId = actorId,
                    CorrelationId = correlationId,
                    After = JsonSerializer.Serialize(new
                    {
                        policyNumber,
                        version,
                        effectiveDate = storedEffectiveDate,
                        fileName = safeFileName,
                        chunksCreated,
                        chunksSkipped = totalSkipped,
                        replayedChunks = existingChunksSkipped,
                        inUploadDuplicates,
                        embeddingsBackfilled,
                        conflictingEffectiveDate
                    }),
                    CreatedAt = DateTime.UtcNow
                });

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                return new IngestionResult
                {
                    DocumentReference = safeFileName,
                    Status = DocumentStatus.Completed,
                    BatchId = batchId,
                    ChunksCreated = chunksCreated,
                    ChunksSkipped = totalSkipped,
                    EmbeddingsBackfilled = embeddingsBackfilled,
                    CorrelationId = correlationId,
                    FailureKind = IngestionFailureKind.None,
                    ConflictingEffectiveDate = conflictingEffectiveDate,
                    PolicyId = policyId,
                    PolicyVersionId = policyVersionId
                };
            }
            catch (OperationCanceledException)
            {
                await SafeRollbackAsync(tx);
                _db.ChangeTracker.Clear();
                throw;
            }
            catch (DbUpdateException ex) when (attempt < MaxCommitAttempts && IsRecognizedIngestionUniqueViolation(ex))
            {
                _logger.LogWarning(ex,
                    "Concurrent ingestion uniqueness race for {PolicyNumber} v{Version} (attempt {Attempt}/{MaxAttempts}); rolling back and reloading winning state.",
                    policyNumber, version, attempt, MaxCommitAttempts);
                await SafeRollbackAsync(tx);
                _db.ChangeTracker.Clear();
            }
            catch
            {
                await SafeRollbackAsync(tx);
                _db.ChangeTracker.Clear();
                throw;
            }
        }

        throw new InvalidOperationException(
            $"Document ingestion could not complete after {MaxCommitAttempts} attempts due to concurrent modifications.");
    }

    private static PolicyChunkEmbedding NewEmbeddingEntity(Guid chunkId, PreparedVector vector) => new()
    {
        Id = Guid.NewGuid(),
        PolicyChunkId = chunkId,
        PolicyChunk = null!,
        Provider = vector.Provider,
        Model = vector.Model,
        Vector = vector.Vector,
        CreatedAt = DateTime.UtcNow
    };

    private static PreparedVector CreateFallbackVector(string text) => new(
        DeterministicEmbeddingGenerator.FallbackProviderName,
        DeterministicEmbeddingGenerator.FallbackModelName,
        DeterministicEmbeddingGenerator.Generate(text));

    private static (List<PreparedChunk> UniqueChunks, int InUploadDuplicates) PrepareAndDeduplicatePayloads(
        string policyNumber,
        int version,
        IReadOnlyList<IngestedChunkPayload> payloads)
    {
        var unique = new List<PreparedChunk>();
        var seenCanonicalHashes = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = 0;

        foreach (var payload in payloads)
        {
            var content = payload.Content?.Trim() ?? string.Empty;
            if (content.Length == 0)
                continue;

            var section = Truncate(
                string.IsNullOrWhiteSpace(payload.Section) ? "General" : payload.Section.Trim(),
                MaxSectionOrClauseLength);
            var clause = Truncate(
                string.IsNullOrWhiteSpace(payload.Clause) ? section : payload.Clause.Trim(),
                MaxSectionOrClauseLength);

            var canonicalHash = PolicyContentHasher.ComputeCanonical(section, clause, content);
            if (!seenCanonicalHashes.Add(canonicalHash))
            {
                duplicates++;
                continue;
            }

            var candidateHashes = PolicyContentHasher.GetLookupCandidates(
                policyNumber, version, section, clause, content);

            unique.Add(new PreparedChunk(
                section,
                clause,
                payload.Page,
                content,
                canonicalHash,
                EstimateTokens(content),
                $"{section} {clause}\n{content}",
                candidateHashes));
        }

        return (unique, duplicates);
    }

    private static ExistingChunkSnapshot?[] MatchChunks(
        string policyNumber,
        int version,
        IReadOnlyList<PreparedChunk> uniqueChunks,
        IReadOnlyList<ExistingChunkSnapshot> existingSnapshots)
    {
        var matches = new ExistingChunkSnapshot?[uniqueChunks.Count];
        if (existingSnapshots.Count == 0)
            return matches;

        var byHash = new Dictionary<string, List<ExistingChunkSnapshot>>(StringComparer.OrdinalIgnoreCase);
        foreach (var snap in existingSnapshots)
        {
            if (!byHash.TryGetValue(snap.ContentHash, out var bucket))
            {
                bucket = new List<ExistingChunkSnapshot>(1);
                byHash[snap.ContentHash] = bucket;
            }
            bucket.Add(snap);
        }

        for (var i = 0; i < uniqueChunks.Count; i++)
        {
            var incoming = uniqueChunks[i];
            ExistingChunkSnapshot? best = null;
            var bestRank = int.MaxValue;

            foreach (var candidateHash in incoming.CandidateHashes)
            {
                if (!byHash.TryGetValue(candidateHash, out var bucket))
                    continue;

                foreach (var stored in bucket)
                {
                    var rank = PolicyContentHasher.MatchRank(
                        stored.Section,
                        stored.Clause,
                        stored.Content,
                        stored.ContentHash,
                        policyNumber,
                        version,
                        incoming.Section,
                        incoming.Clause,
                        incoming.Content);

                    if (rank > 0 && rank < bestRank)
                    {
                        bestRank = rank;
                        best = stored;
                    }
                }
            }

            matches[i] = best;
        }

        return matches;
    }

    private static PolicyVersion? SelectPredecessor(
        IReadOnlyList<PolicyVersion> existingVersions,
        int newVersion,
        DateTime newEffectiveDateUtc)
        => existingVersions
            .Where(v => v.Status != PolicyVersionStatus.Retired &&
                        v.Version < newVersion &&
                        NormalizeEffectiveDate(v.EffectiveDate) <= newEffectiveDateUtc)
            .OrderByDescending(v => NormalizeEffectiveDate(v.EffectiveDate))
            .ThenByDescending(v => v.Version)
            .FirstOrDefault();

    private static bool IsRecognizedIngestionUniqueViolation(DbUpdateException ex)
    {
        for (Exception? current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pg &&
                string.Equals(pg.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(pg.ConstraintName) &&
                    RecognizedUniqueConstraints.Contains(pg.ConstraintName))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(pg.TableName) &&
                    RecognizedIngestionTables.Contains(pg.TableName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static async Task SafeRollbackAsync(IDbContextTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch
        {
            // Do not mask the original persistence or cancellation exception.
        }
    }

    private static bool HasEmbeddingKey(
        IReadOnlySet<(string Provider, string Model)> keys,
        string provider,
        string model)
        => keys.Any(k =>
            string.Equals(k.Provider, provider, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(k.Model, model, StringComparison.Ordinal));

    public static DateTime NormalizeEffectiveDate(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // Normalize CRLF and standalone CR to LF, and replace tabs and non-breaking
        // spaces with single spaces so adjacent words are never joined.
        return text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace('\t', ' ')
            .Replace('\u00A0', ' ');
    }

    private static int EstimateTokens(string text)
        => (int)Math.Ceiling(text.Length / 4d);

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static IngestionResult Failure(
        string documentReference,
        IngestionFailureKind kind,
        string error,
        string correlationId) => new()
    {
        DocumentReference = documentReference,
        Status = DocumentStatus.Failed,
        ChunksCreated = 0,
        ChunksSkipped = 0,
        EmbeddingsBackfilled = 0,
        Error = error,
        CorrelationId = correlationId,
        FailureKind = kind
    };

    private sealed record PreparedChunk(
        string Section,
        string Clause,
        int? Page,
        string Content,
        string CanonicalHash,
        int TokenCount,
        string EmbeddingText,
        IReadOnlyList<string> CandidateHashes);

    private sealed record PreparedVector(string Provider, string Model, float[] Vector);

    private sealed class PreparedEmbeddingSet
    {
        public PreparedVector? RealOllama { get; set; }
        public PreparedVector? FallbackOllama { get; set; }
        public PreparedVector? Gemini { get; set; }
    }

    private sealed record LoadedVersionState(
        Policy? Policy,
        PolicyVersion? Version,
        IReadOnlyList<PolicyVersion> AllVersions,
        IReadOnlyList<ExistingChunkSnapshot> ExistingChunks);

    private sealed class EmbeddingKeyComparer : IEqualityComparer<(string Provider, string Model)>
    {
        public static readonly EmbeddingKeyComparer Instance = new();

        public bool Equals((string Provider, string Model) x, (string Provider, string Model) y)
            => string.Equals(x.Provider, y.Provider, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(x.Model, y.Model, StringComparison.Ordinal);

        public int GetHashCode((string Provider, string Model) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Provider),
                StringComparer.Ordinal.GetHashCode(obj.Model));
    }
}
