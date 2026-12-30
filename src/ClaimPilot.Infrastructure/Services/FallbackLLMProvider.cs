using System.Runtime.CompilerServices;

using Microsoft.Extensions.Logging;

using ClaimPilot.Application.Interfaces.AI;

namespace ClaimPilot.Infrastructure.Services;

/// <summary>Honor the active pipeline. Only ungrounded prompts can be
/// replayed directly on Ollama before any output has been emitted.</summary>
public sealed class FallbackLLMProvider : ILLMProvider
{
    private readonly OllamaLLMProvider _ollama;
    private readonly GeminiLLMProvider _gemini;
    private readonly ILogger<FallbackLLMProvider> _logger;
    private readonly IAiPipelineContext _pipeline;

    public FallbackLLMProvider(OllamaLLMProvider ollama, GeminiLLMProvider gemini, IAiPipelineContext pipeline, ILogger<FallbackLLMProvider> logger)
    {
        _ollama = ollama;
        _gemini = gemini;
        _logger = logger;
        _pipeline = pipeline;
        _ollama.UsageRecorded += ForwardUsageAsync;
        _gemini.UsageRecorded += ForwardUsageAsync;
    }

    public string ProviderName => "gemini-with-ollama-fallback";
    public string ModelName => Selected.ModelName;
    private ILLMProvider Selected => _pipeline.Current == AiPipeline.Ollama ? _ollama : _gemini;

    public Task<LLMResult> CompleteGroundedAsync(string systemPrompt, string userContent, CancellationToken ct)
        => Selected.CompleteAsync(systemPrompt, userContent, null, ct);

    public event UsageRecordedHandler? UsageRecorded;

    public async Task<LLMResult> CompleteAsync(
        string systemPrompt, string userContent, IReadOnlyList<ChatMessage>? history, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_pipeline.Current == AiPipeline.Ollama)
            return await _ollama.CompleteAsync(systemPrompt, userContent, history, ct);

        try
        {
            return await _gemini.CompleteAsync(systemPrompt, userContent, history, ct);
        }
        catch (Exception ex) when (CanFailOver(ex, ct))
        {
            _logger.LogWarning(ex, "Gemini completion failed; using local Ollama pipeline.");
            _pipeline.Select(AiPipeline.Ollama, ex.GetType().Name);
            return await _ollama.CompleteAsync(systemPrompt, userContent, history, ct);
        }
    }

    public async IAsyncEnumerable<LLMResult> StreamCompleteAsync(
        string systemPrompt, string userContent, IReadOnlyList<ChatMessage>? history,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_pipeline.Current == AiPipeline.Ollama)
        {
            await foreach (var part in _ollama.StreamCompleteAsync(systemPrompt, userContent, history, ct))
                yield return part;
            yield break;
        }

        var emitted = false;
        await using var enumerator = _gemini.StreamCompleteAsync(systemPrompt, userContent, history, ct)
            .GetAsyncEnumerator(ct);

        while (true)
        {
            LLMResult result;
            try
            {
                if (!await enumerator.MoveNextAsync())
                    yield break;
                result = enumerator.Current;
            }
            catch (Exception ex) when (!emitted && CanFailOver(ex, ct))
            {
                _logger.LogWarning(ex, "Gemini stream failed before output; using local Ollama pipeline.");
                _pipeline.Select(AiPipeline.Ollama, ex.GetType().Name);
                break;
            }

            emitted = true;
            yield return result;
        }

        await foreach (var result in _ollama.StreamCompleteAsync(systemPrompt, userContent, history, ct))
            yield return result;
    }

    private static bool CanFailOver(Exception exception, CancellationToken ct)
        => !ct.IsCancellationRequested && exception is HttpRequestException or IOException
            or InvalidOperationException or System.Text.Json.JsonException or OperationCanceledException;

    private Task ForwardUsageAsync(UsageRecord record, CancellationToken ct)
        => UsageRecorded?.Invoke(record, ct) ?? Task.CompletedTask;
}
