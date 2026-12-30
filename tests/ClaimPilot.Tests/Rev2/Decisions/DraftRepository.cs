using ClaimPilot.Application.Interfaces.Repositories;
using ClaimPilot.Domain.Entities;

namespace ClaimPilot.Tests.Rev2.Decisions;

internal sealed class DraftRepository : IClaimRepository
{
    public Decision Draft { get; set; } = null!;
    public List<DecisionLetter> Letters { get; } = [];
    public Task<Decision?> GetDecisionForRunAsync(Guid id, CancellationToken ct)
        => Task.FromResult(Draft.AdjudicationRunId == id ? Draft : null);
    public Task AddLetterAsync(DecisionLetter letter, CancellationToken ct)
    {
        Letters.Add(letter);
        return Task.CompletedTask;
    }
    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<Claim?> GetByNumberAsync(string number, CancellationToken ct) => throw new NotSupportedException();
    public Task<Claim?> GetByIdAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<Claim>> GetAllAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<AdjudicationRun> CreateRunAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
    public Task<AdjudicationRun?> GetRunAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
    public Task AddAsync(Claim claim, CancellationToken ct) => throw new NotSupportedException();
    public Task<string> GenerateClaimNumberAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<ClaimDocument> AddDocumentAsync(ClaimDocument document, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> HasDocumentsAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
}
