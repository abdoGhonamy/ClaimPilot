using System.Threading;

using ClaimPilot.Application.Interfaces.AI;

namespace ClaimPilot.Infrastructure.Services;

/// <summary>One holder per run. Child awaits share selections only inside that run.</summary>
public sealed class AiPipelineContext : IAiPipelineContext
{
    private readonly AsyncLocal<State?> _state = new();
    private readonly AiPipeline _primary;

    public AiPipelineContext(string? primary = null)
    {
        _primary = string.Equals(primary, "Ollama", StringComparison.OrdinalIgnoreCase)
            ? AiPipeline.Ollama : AiPipeline.Gemini;
        IsDeterministic = string.Equals(primary, "Deterministic", StringComparison.OrdinalIgnoreCase);
    }

    public AiPipeline Current => _state.Value?.Pipeline ?? _primary;
    public string? FallbackReason => _state.Value?.Reason;
    public string? RunId => _state.Value?.RunId;
    public string? CorrelationId => _state.Value?.CorrelationId;
    public bool IsDeterministic { get; }

    public IDisposable BeginRun(string? runId = null, string? correlationId = null)
    {
        var previous = _state.Value;
        var initial = previous is { RunId: null } ? previous.Pipeline : _primary;
        _state.Value = new State(initial, runId ?? Guid.NewGuid().ToString(),
            correlationId ?? previous?.CorrelationId ?? System.Diagnostics.Activity.Current?.TraceId.ToString());
        return new Scope(this, previous);
    }

    public void Select(AiPipeline pipeline, string? reason = null)
    {
        if (_state.Value is { RunId: not null } state)
        {
            state.Pipeline = pipeline;
            state.Reason = reason;
        }
        else
        {
            // Unscoped callers must not mutate an inherited ambient object.
            _state.Value = new State(pipeline, null, null) { Reason = reason };
        }
    }

    private sealed class State(AiPipeline pipeline, string? runId, string? correlationId)
    {
        public AiPipeline Pipeline { get; set; } = pipeline;
        public string? Reason { get; set; }
        public string? RunId { get; } = runId;
        public string? CorrelationId { get; } = correlationId;
    }

    private sealed class Scope(AiPipelineContext owner, State? previous) : IDisposable
    {
        public void Dispose() => owner._state.Value = previous;
    }
}

public sealed class EmbeddingProviderResolver : IEmbeddingProviderResolver
{
    private readonly GeminiEmbeddingProvider _gemini;
    private readonly OllamaEmbeddingProvider _ollama;
    public EmbeddingProviderResolver(GeminiEmbeddingProvider gemini, OllamaEmbeddingProvider ollama)
        => (_gemini, _ollama) = (gemini, ollama);
    public IEmbeddingProvider Get(AiPipeline pipeline) => pipeline == AiPipeline.Gemini ? _gemini : _ollama;
}
