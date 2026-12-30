namespace ClaimPilot.Infrastructure.Services;

/// <summary>
/// Shared normalized 768-dimension deterministic embedding fallback used when
/// Ollama is unavailable or the application runs in Deterministic mode.
/// </summary>
public static class DeterministicEmbeddingGenerator
{
    public const int Dimensions = 768;
    public const string FallbackProviderName = "ollama";
    public const string FallbackModelName = "deterministic-local-fallback";

    /// <summary>
    /// Produces a deterministic, unit-normalized 768-dim vector matching the
    /// seeded fallback representation.
    /// </summary>
    public static float[] Generate(string text)
    {
        text ??= string.Empty;
        var result = new float[Dimensions];
        uint hash = 2166136261;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= 16777619;
            result[hash % Dimensions] += 1f;
        }
        for (var i = 1; i < text.Length; i++)
        {
            hash ^= (uint)text[i - 1] * 31u;
            hash *= 16777619;
            result[(hash + (uint)i) % Dimensions] += 0.5f;
        }

        var norm = 0f;
        foreach (var v in result) norm += v * v;
        norm = MathF.Sqrt(norm);
        if (norm == 0f || !float.IsFinite(norm)) norm = 1f;
        for (var i = 0; i < result.Length; i++) result[i] /= norm;
        return result;
    }

    /// <summary>
    /// Verifies that an embedding vector has exactly 768 finite floating-point values.
    /// </summary>
    public static bool IsValidVector(float[]? vector)
    {
        if (vector is null || vector.Length != Dimensions)
            return false;

        for (var i = 0; i < vector.Length; i++)
        {
            if (!float.IsFinite(vector[i]))
                return false;
        }

        return true;
    }
}
