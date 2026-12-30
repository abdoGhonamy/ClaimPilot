using System.Text;
using System.Xml.Linq;

using UglyToad.PdfPig.Content;

using UglyToad.PdfPig;

using ClaimPilot.Application.Interfaces.Documents;

namespace ClaimPilot.Infrastructure.Services.Documents;

/// <summary>PDF text extractor using PdfPig (pure managed .NET).</summary>
public sealed class PdfTextExtractor : IFileTextExtractor
{
    public bool Supports(string contentType, string fileName)
        => contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) ||
           fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    public Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct)
    {
        var sections = new List<ExtractedSection>();
        using var pdf = PdfDocument.Open(content);

        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var text = ReconstructPageLines(page);
            var section = new ExtractedSection("page", string.Empty, (int)page.Number, text);
            sections.Add(section);
        }

        var fullText = string.Join('\n', sections.Select(s => s.Text));
        return Task.FromResult(new ExtractedDocument(fullText, sections));
    }

    private static string ReconstructPageLines(Page page)
    {
        // Letter baselines are independent of glyph descenders. Anchor each
        // line to its first word so small offsets cannot accumulate into the
        // next visual line.
        var words = page.GetWords()
            .Where(w => !string.IsNullOrWhiteSpace(w.Text))
            .Select(w => new
            {
                Word = w,
                Baseline = w.Letters.Count > 0
                    ? Median(w.Letters.Select(l => l.StartBaseLine.Y))
                    : w.BoundingBox.Bottom,
                Height = w.BoundingBox.Height
            })
            .OrderByDescending(w => w.Baseline)
            .ThenBy(w => w.Word.BoundingBox.Left);

        var lines = new List<(string Text, double Baseline, double Height)>();
        var current = new List<Word>();
        double anchor = 0, anchorHeight = 0;

        void Flush()
        {
            if (current.Count == 0) return;
            lines.Add((string.Join(" ", current.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)),
                anchor, Median(current.Select(w => w.BoundingBox.Height))));
            current.Clear();
        }

        foreach (var w in words)
        {
            var tolerance = Math.Clamp(Math.Min(anchorHeight, w.Height) * .3, 1.5, 4.0);
            if (current.Count > 0 && Math.Abs(w.Baseline - anchor) > tolerance)
                Flush();
            if (current.Count == 0)
            {
                anchor = w.Baseline;
                anchorHeight = w.Height;
            }
            current.Add(w.Word);
        }
        Flush();

        // PDF has no paragraph markers. Preserve conspicuous vertical gaps
        // while keeping ordinary line wrapping as a single line break.
        var gaps = lines.Zip(lines.Skip(1), (a, b) => a.Baseline - b.Baseline)
            .Where(g => g > 0).Order().ToArray();
        var typicalGap = gaps.Length > 1 ? Median(gaps.Take((gaps.Length + 1) / 2)) : 0;
        var text = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                var gap = lines[i - 1].Baseline - lines[i].Baseline;
                var threshold = Math.Max(typicalGap * 1.6,
                    Math.Max(lines[i - 1].Height, lines[i].Height) * 2.0);
                text.Append(gap > threshold ? "\n\n" : "\n");
            }
            text.Append(lines[i].Text);
        }
        return PolicyTextNormalizer.Normalize(text.ToString());
    }

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
    }
}

/// <summary>Markdown text extractor.</summary>
public sealed class MarkdownTextExtractor : IFileTextExtractor
{
    public bool Supports(string contentType, string fileName)
        => contentType.Contains("markdown", StringComparison.OrdinalIgnoreCase) ||
           contentType.Equals("text/markdown", StringComparison.OrdinalIgnoreCase) ||
           fileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    public async Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct)
    {
        using var reader = new StreamReader(content);
        var text = PolicyTextNormalizer.Normalize(await reader.ReadToEndAsync(ct));
        var sections = new List<ExtractedSection>
        {
            new ExtractedSection("markdown", string.Empty, null, text)
        };
        return new ExtractedDocument(text, sections);
    }
}

/// <summary>DOCX text extractor (reads word/document.xml from the Open XML zip).</summary>
public sealed class DocxTextExtractor : IFileTextExtractor
{
    public bool Supports(string contentType, string fileName)
        => contentType.Equals("application/vnd.openxmlformats-officedocument.wordprocessingml.document",
               StringComparison.OrdinalIgnoreCase) ||
           fileName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase);

    public Task<ExtractedDocument> ExtractAsync(Stream content, string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var archive = new System.IO.Compression.ZipArchive(content, System.IO.Compression.ZipArchiveMode.Read);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidOperationException("Invalid DOCX: missing word/document.xml.");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var paragraphs = new List<string>();
        foreach (var paragraph in doc.Descendants(w + "p"))
        {
            ct.ThrowIfCancellationRequested();
            // Preserve separators represented by WordprocessingML elements
            // instead of concatenating the words on either side of a tab/break.
            var text = string.Concat(paragraph.Descendants().Select(node =>
                node.Name == w + "t" ? node.Value :
                node.Name == w + "tab" ? " " :
                node.Name == w + "br" || node.Name == w + "cr" ? "\n" : string.Empty));
            if (!string.IsNullOrWhiteSpace(text)) paragraphs.Add(text);
        }

        var fullText = PolicyTextNormalizer.Normalize(string.Join("\n\n", paragraphs));
        var sections = new List<ExtractedSection>
        {
            new ExtractedSection("docx", string.Empty, null, fullText)
        };

        return Task.FromResult(new ExtractedDocument(fullText, sections));
    }
}