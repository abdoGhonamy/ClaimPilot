using Microsoft.EntityFrameworkCore;

using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Domain.Entities;

namespace ClaimPilot.Infrastructure.Repositories;

public sealed class ChunkRepository : IChunkRepository
{
    private readonly Data.AppDbContext _db;

    public ChunkRepository(Data.AppDbContext db)
    {
        _db = db;
    }

    public Task<bool> ExistsByHashAsync(string contentHash, CancellationToken ct)
        => _db.PolicyChunks.AsNoTracking().AnyAsync(c => c.ContentHash == contentHash, ct);

    public Task<bool> ExistsByHashAsync(Guid policyVersionId, string contentHash, CancellationToken ct)
        => _db.PolicyChunks.AsNoTracking().AnyAsync(
            c => c.PolicyVersionId == policyVersionId && c.ContentHash == contentHash, ct);

    public async Task<IReadOnlyList<ExistingChunkSnapshot>> GetExistingByVersionAndHashesAsync(
        Guid policyVersionId,
        IReadOnlyCollection<string> candidateHashes,
        CancellationToken ct)
    {
        if (candidateHashes.Count == 0)
            return Array.Empty<ExistingChunkSnapshot>();

        var hashList = candidateHashes
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hashList.Count == 0)
            return Array.Empty<ExistingChunkSnapshot>();

        var rows = await _db.PolicyChunks
            .AsNoTracking()
            .Where(c => c.PolicyVersionId == policyVersionId && hashList.Contains(c.ContentHash))
            .Select(c => new
            {
                c.Id,
                c.Section,
                c.Clause,
                c.Content,
                c.ContentHash,
                HasLegacyEmbedding = c.Embedding != null,
                Embeddings = c.Embeddings.Select(e => new { e.Provider, e.Model }).ToList()
            })
            .ToListAsync(ct);

        return rows.Select(r => new ExistingChunkSnapshot(
                r.Id,
                r.Section,
                r.Clause,
                r.Content,
                r.ContentHash,
                r.HasLegacyEmbedding,
                r.Embeddings
                    .Select(e => (e.Provider, e.Model))
                    .ToHashSet(EmbeddingKeyComparer.Instance)))
            .ToList();
    }

    public Task AddAsync(PolicyChunk chunk, CancellationToken ct)
    {
        PrepareForInsert(chunk);
        _db.PolicyChunks.Add(chunk);
        return _db.SaveChangesAsync(ct);
    }

    public Task AddRangeAsync(IEnumerable<PolicyChunk> chunks, CancellationToken ct)
    {
        var list = chunks.ToList();
        foreach (var chunk in list)
            PrepareForInsert(chunk);

        _db.PolicyChunks.AddRange(list);
        return _db.SaveChangesAsync(ct);
    }

    public Task SaveChangesAsync(CancellationToken ct) => _db.SaveChangesAsync(ct);

    private void PrepareForInsert(PolicyChunk chunk)
    {
        if (chunk.Id == Guid.Empty)
            chunk.Id = Guid.NewGuid();

        if (chunk.PolicyVersionId == Guid.Empty && chunk.PolicyVersion is not null)
            chunk.PolicyVersionId = chunk.PolicyVersion.Id;

        if (chunk.PolicyVersion is not null && _db.Entry(chunk.PolicyVersion).State == EntityState.Detached)
            chunk.PolicyVersion = null!;

        foreach (var embedding in chunk.Embeddings)
        {
            if (embedding.Id == Guid.Empty)
                embedding.Id = Guid.NewGuid();
            embedding.PolicyChunkId = chunk.Id;
        }
    }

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