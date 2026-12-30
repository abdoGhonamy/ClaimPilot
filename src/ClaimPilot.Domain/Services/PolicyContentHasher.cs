using System.Security.Cryptography;
using System.Text;

namespace ClaimPilot.Domain.Services;

public static class PolicyContentHasher
{
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // The database key also includes PolicyVersionId. Preserve historical hashes on replay.
    public static string ComputeCanonical(string section, string clause, string content)
        => Hash($"v2|{section}|{clause}|{content}");

    public static string[] GetLookupCandidates(string policyNumber, int version, string section, string clause, string content)
        => [ComputeCanonical(section, clause, content),
            Hash($"{policyNumber}|v{version}|{section}|{clause}|{content}"), Hash(content)];
}
