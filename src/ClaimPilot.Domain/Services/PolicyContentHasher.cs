using System.Security.Cryptography;
using System.Text;

namespace ClaimPilot.Domain.Services;

/// <summary>
/// Canonical and legacy-compatible chunk content hashing for policy wordings.
///
/// Hash formats:
/// - Canonical (v2, all new rows in ingestion and seeding):
///   lowercase SHA-256 of UTF-8 <c>v2|{Section}|{Clause}|{Content}</c>.
///   Version uniqueness is enforced structurally by <c>IX_PolicyChunks_PolicyVersionId_ContentHash</c>.
/// - Legacy ingestion:
///   lowercase SHA-256 of UTF-8 <c>{policyNumber}|v{version}|{Section}|{Clause}|{Content}</c>.
/// - Legacy seed:
///   lowercase SHA-256 of UTF-8 <c>{Content}</c>.
///
/// Legacy matches are always verified against stored content and location so distinct
/// clauses carrying identical boilerplate text are never conflated.
/// </summary>
public static class PolicyContentHasher
{
    public static string ComputeCanonical(string section, string clause, string content)
        => Sha256Lower($"v2|{section}|{clause}|{content}");

    public static string ComputeLegacyIngestion(
        string policyNumber,
        int version,
        string section,
        string clause,
        string content)
        => Sha256Lower($"{policyNumber}|v{version}|{section}|{clause}|{content}");

    public static string ComputeLegacySeed(string content)
        => Sha256Lower(content);

    /// <summary>
    /// Returns the distinct candidate hashes (canonical, legacy ingestion, legacy seed)
    /// used for version-scoped batch lookups without mutating historical rows.
    /// </summary>
    public static IReadOnlyList<string> GetLookupCandidates(
        string policyNumber,
        int version,
        string section,
        string clause,
        string content)
    {
        var canonical = ComputeCanonical(section, clause, content);
        var legacyIngestion = ComputeLegacyIngestion(policyNumber, version, section, clause, content);
        var legacySeed = ComputeLegacySeed(content);

        var candidates = new List<string>(3) { canonical };
        if (!string.Equals(legacyIngestion, canonical, StringComparison.Ordinal))
            candidates.Add(legacyIngestion);
        if (!string.Equals(legacySeed, canonical, StringComparison.Ordinal) &&
            !string.Equals(legacySeed, legacyIngestion, StringComparison.Ordinal))
            candidates.Add(legacySeed);
        return candidates;
    }

    /// <summary>
    /// Confirms whether a stored chunk row represents the same chunk as an incoming payload.
    /// Verifies both hash compatibility and stored content/location so distinct clauses stay distinct.
    /// Returns a match rank (1 = canonical, 2 = legacy ingestion, 3 = legacy seed, 0 = no match).
    /// </summary>
    public static int MatchRank(
        string storedSection,
        string storedClause,
        string storedContent,
        string storedHash,
        string policyNumber,
        int version,
        string incomingSection,
        string incomingClause,
        string incomingContent)
    {
        if (!string.Equals(storedContent, incomingContent, StringComparison.Ordinal))
            return 0;

        var sameLocation =
            string.Equals(storedSection, incomingSection, StringComparison.Ordinal) &&
            string.Equals(storedClause, incomingClause, StringComparison.Ordinal);

        var canonical = ComputeCanonical(incomingSection, incomingClause, incomingContent);
        if (string.Equals(storedHash, canonical, StringComparison.OrdinalIgnoreCase))
            return sameLocation ? 1 : 0;

        var legacyIngestion = ComputeLegacyIngestion(policyNumber, version, incomingSection, incomingClause, incomingContent);
        if (string.Equals(storedHash, legacyIngestion, StringComparison.OrdinalIgnoreCase))
            return sameLocation ? 2 : 0;

        var legacySeed = ComputeLegacySeed(incomingContent);
        if (string.Equals(storedHash, legacySeed, StringComparison.OrdinalIgnoreCase))
            return sameLocation ? 3 : 0;

        return 0;
    }

    public static bool MatchesExisting(
        string storedSection,
        string storedClause,
        string storedContent,
        string storedHash,
        string policyNumber,
        int version,
        string incomingSection,
        string incomingClause,
        string incomingContent)
        => MatchRank(
            storedSection,
            storedClause,
            storedContent,
            storedHash,
            policyNumber,
            version,
            incomingSection,
            incomingClause,
            incomingContent) > 0;

    private static string Sha256Lower(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
