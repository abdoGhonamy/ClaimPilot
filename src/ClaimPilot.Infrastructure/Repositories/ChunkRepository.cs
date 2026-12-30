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

    public Task<bool> ExistsByHashAsync(Guid policyVersionId, string contentHash, CancellationToken ct)
        => _db.PolicyChunks.AsNoTracking().AnyAsync(c => c.PolicyVersionId == policyVersionId && c.ContentHash == contentHash, ct);

    public async Task<IReadOnlyList<StoredChunk>> GetByVersionAndHashesAsync(
        Guid policyVersionId, IReadOnlyCollection<string> hashes, CancellationToken ct)
        => await _db.PolicyChunks.AsNoTracking()
            .Where(c => c.PolicyVersionId == policyVersionId && hashes.Contains(c.ContentHash))
            .Select(c => new StoredChunk(c.Id, c.Section, c.Clause, c.Content, c.ContentHash,
                c.Embeddings.Select(e => new EmbeddingKey(e.Provider, e.Model)).ToList()))
            .ToListAsync(ct);

    private PolicyChunk Prepare(PolicyChunk chunk)
    {
        if (chunk.PolicyVersion is { } parent)
        {
            if (chunk.PolicyVersionId == Guid.Empty) chunk.PolicyVersionId = parent.Id;
            if (chunk.PolicyVersionId != parent.Id || _db.Entry(parent).State == EntityState.Detached)
                chunk.PolicyVersion = null!;
        }
        return chunk;
    }

    public Task AddAsync(PolicyChunk chunk, CancellationToken ct)
    {
        _db.PolicyChunks.Add(Prepare(chunk));
        return _db.SaveChangesAsync(ct);
    }

    public Task AddRangeAsync(IEnumerable<PolicyChunk> chunks, CancellationToken ct)
    {
        _db.PolicyChunks.AddRange(chunks.Select(Prepare));
        return _db.SaveChangesAsync(ct);
    }

    public Task SaveChangesAsync(CancellationToken ct) => _db.SaveChangesAsync(ct);
}