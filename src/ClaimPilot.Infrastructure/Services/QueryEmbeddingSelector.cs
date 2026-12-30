using Microsoft.Extensions.Logging;

using ClaimPilot.Application.Interfaces.AI;

namespace ClaimPilot.Infrastructure.Services;

/// <summary>Only embed a question if this exact model indexed the pinned wording.</summary>
public sealed class QueryEmbeddingSelector(
    IEmbeddingProviderResolver providers, IAiPipelineContext pipeline, ILogger logger)
{
    public async Task<EmbeddingResult?> SelectAsync(Guid versionId, string question,
        Func<Guid, string, string, CancellationToken, Task<bool>> hasIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pipeline.IsDeterministic) return null;

        if (pipeline.Current == AiPipeline.Gemini)
        {
            var gemini = await TryEmbedAsync(AiPipeline.Gemini);
            if (gemini is not null) return gemini;
        }

        return await TryEmbedAsync(AiPipeline.Ollama);

        async Task<EmbeddingResult?> TryEmbedAsync(AiPipeline candidate)
        {
            var provider = providers.Get(candidate);
            if (provider.ModelName == "deterministic-local-fallback" ||
                !await hasIndex(versionId, provider.ProviderName, provider.ModelName, ct))
                return null;

            if (pipeline.Current != candidate)
                pipeline.Select(candidate, "Gemini index unavailable for pinned version and model");

            try
            {
                var vector = await provider.EmbedAsync(question, ct);
                ct.ThrowIfCancellationRequested();
                if (vector.Provider != provider.ProviderName || vector.Model != provider.ModelName)
                    throw new InvalidDataException("Unexpected embedding provider or model.");
                EmbeddingValidation.Validate(vector.Vector);
                return vector;
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                logger.LogWarning(ex, "Embedding failed for {Provider} on {Version}", candidate, versionId);
                if (candidate == AiPipeline.Gemini)
                    pipeline.Select(AiPipeline.Ollama, ex.GetType().Name);
                return null;
            }
        }
    }
}

internal static class EmbeddingValidation
{
    public static void Validate(float[] vector)
    {
        if (vector.Length != 768 || !Array.TrueForAll(vector, float.IsFinite))
            throw new InvalidDataException("Expected exactly 768 finite embedding components.");
    }

    public static void ValidateBatch(IReadOnlyList<string> texts, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(texts);
        if (texts.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Embedding inputs must contain text.", nameof(texts));
    }
}
