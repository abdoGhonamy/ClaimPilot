using System.Text;
using System.Text.RegularExpressions;

using ClaimPilot.Application.Interfaces.Documents;

namespace ClaimPilot.Infrastructure.Services.Documents;

/// <summary>
/// Heading-aware chunking strategy. Splits the document text at detected
/// headings (known insurance headings, markdown "#" lines, numbered headings)
/// and emits one or more chunks per section. Sets Section, Clause and Page on
/// every chunk so citations and downstream extraction can reference exact
/// locations.
/// </summary>
public sealed class StructuralChunkingStrategy : IChunkingStrategy
{
    private const int MaxChunkChars = 1000;
    private const int MaxSectionChars = 200;

    private static readonly HashSet<string> KnownHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "Declarations",
        "Insuring Agreement",
        "Covered Perils",
        "Exclusions",
        "Conditions",
        "Policy Conditions and Claim Procedures",
        "Claims & Incident Reporting",
        "Limits of Liability",
        "Deductible",
        "Coinsurance",
        "Definitions",
        "Execution"
    };

    private static readonly Regex MarkdownHeading = new(
        @"^#{1,6}\s+(?<t>.+?)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex EmptyHeading = new(
        @"^(?:#{1,6}(?:\s+#+)?\s*:?|(?:SECTION\s+\d+[.:]?|\d+\.)\s+:)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NumberedHeading = new(
        @"^(?:SECTION\s+\d+[\.:]?|\d+\.)\s+(?<t>\S.{0,80})$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public IReadOnlyList<IngestedChunkPayload> Chunk(ExtractedDocument doc)
    {
        var chunks = new List<IngestedChunkPayload>();
        var buffer = new StringBuilder();
        var currentSection = "General";
        int? currentPage = null;

        void Flush()
        {
            var text = buffer.ToString().Trim();
            buffer.Clear();
            if (text.Length == 0) return;

            var parts = SplitAtBoundaries(text, MaxChunkChars);
            for (var i = 0; i < parts.Count; i++)
            {
                var clause = parts.Count == 1
                    ? currentSection
                    : $"{currentSection} ({i + 1})";

                chunks.Add(new IngestedChunkPayload
                {
                    Content = parts[i],
                    Section = Truncate(currentSection, MaxSectionChars),
                    Clause = Truncate(clause, MaxSectionChars),
                    Page = currentPage
                });
            }
        }

        foreach (var section in doc.Sections)
        {
            // A citation has one page. Keep headings across page transitions,
            // but start a new buffer before accepting text from another page.
            if (currentPage != section.Page)
            {
                Flush();
                currentPage = section.Page;
            }

            var normalized = PolicyTextNormalizer.Normalize(section.Text ?? string.Empty);
            foreach (var rawLine in normalized.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    if (buffer.Length > 0) buffer.Append('\n');
                    continue;
                }
                if (EmptyHeading.IsMatch(line)) continue;

                var heading = DetectHeading(line);
                if (heading is not null)
                {
                    Flush();
                    currentSection = heading;
                    continue;
                }

                buffer.Append(line).Append('\n');
            }
        }

        Flush();
        return chunks;
    }

    private static string? DetectHeading(string line)
    {
        var trimmed = line.TrimEnd(':').Trim();

        if (KnownHeadings.Contains(trimmed))
            return trimmed;

        var md = MarkdownHeading.Match(line);
        if (md.Success)
        {
            var title = Regex.Replace(md.Groups["t"].Value, @"\s+#+\s*$", "").Trim().TrimEnd(':').Trim();
            if (title.Length > 0) return title;
        }

        var num = NumberedHeading.Match(line);
        if (num.Success)
        {
            var title = num.Groups["t"].Value.Trim().TrimEnd(':').Trim();
            if (title.Length > 0) return title;
        }

        return null;
    }

    private static List<string> SplitAtBoundaries(string text, int max)
    {
        var result = new List<string>();
        var offset = 0;

        while (offset < text.Length)
        {
            while (offset < text.Length && char.IsWhiteSpace(text[offset])) offset++;
            if (offset == text.Length) break;
            if (text.Length - offset <= max)
            {
                result.Add(text[offset..].TrimEnd());
                break;
            }

            // Look back from the ceiling. Each category falls back only if
            // no higher-priority boundary fits inside the current chunk.
            var end = offset + max;
            var paragraph = 0;
            var sentence = 0;
            var line = 0;
            var word = 0;
            for (var i = offset + 1; i <= end; i++)
            {
                if (!char.IsWhiteSpace(text[i])) continue;
                if (!char.IsWhiteSpace(text[i - 1]))
                {
                    word = i;
                    if (text[i - 1] is '.' or '!' or '?') sentence = i;
                }
                if (text[i] == '\n')
                {
                    line = i;
                    if (text[i - 1] == '\n') paragraph = i;
                }
            }

            var cut = paragraph > offset ? paragraph :
                sentence > offset ? sentence :
                line > offset ? line :
                word > offset ? word : end;

            // A long token may contain supplementary Unicode characters.
            // Do not split a UTF-16 surrogate pair across two chunks.
            if (char.IsHighSurrogate(text[cut - 1]) && char.IsLowSurrogate(text[cut])) cut--;
            var part = text[offset..cut].TrimEnd();
            if (part.Length > 0) result.Add(part);
            offset = cut;
        }

        return result;
    }

    private static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;
        return value[..(char.IsHighSurrogate(value[max - 1]) && char.IsLowSurrogate(value[max])
            ? max - 1 : max)];
    }
}