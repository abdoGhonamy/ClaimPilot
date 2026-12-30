namespace ClaimPilot.Infrastructure.Services;

/// <summary>Normalized seed-compatible placeholder. Never compare against real model vectors.</summary>
public static class DeterministicEmbeddingGenerator
{
    public const string Model = "deterministic-local-fallback";
    public static float[] Generate(string text)
    {
        const int dims = 768;
        var result = new float[dims];
        uint hash = 2166136261;
        foreach (var ch in text)
        {
            hash ^= ch;
            hash *= 16777619;
            result[hash % dims] += 1f;
        }
        for (var i = 1; i < text.Length; i++)
        {
            hash ^= (uint)text[i - 1] * 31u;
            hash *= 16777619;
            result[(hash + (uint)i) % dims] += 0.5f;
        }

        var norm = 0f;
        foreach (var v in result) norm += v * v;
        norm = MathF.Sqrt(norm);
        if (norm == 0f) norm = 1f;
        for (var i = 0; i < result.Length; i++) result[i] /= norm;
        return result;
    }
}
