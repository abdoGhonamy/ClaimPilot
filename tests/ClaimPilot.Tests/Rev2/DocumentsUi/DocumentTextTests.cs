using System.IO.Compression;
using System.Text;
using ClaimPilot.Application.Interfaces.Documents;
using ClaimPilot.Infrastructure.Services.Documents;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace ClaimPilot.Tests.Rev2.DocumentsUi;

public sealed class DocumentTextTests
{
    [Fact]
    public async Task PdfReconstructsDescendersAndKeepsNearbyLinesAndParagraphs()
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(PageSize.A4);
        // Write the words out of reading order. Mixed glyph descenders used to
        // cause sorting by bottom coordinates to scramble this sentence.
        foreach (var (word, x, y) in new[]
        {
            ("explosion.", 286d, 700d), ("perils", 112d, 700d),
            ("flood,", 227d, 700d), ("Covered", 60d, 700d),
            ("and", 260d, 700d), ("include", 145d, 700d), ("fire,", 199d, 700d)
        })
            page.AddText(word, 12, new PdfPoint(x, y), font);
        page.AddText("A second nearby line.", 12, new PdfPoint(60, 686), font);
        page.AddText("A separate paragraph.", 12, new PdfPoint(60, 650), font);

        using var stream = new MemoryStream(builder.Build());
        var doc = await new PdfTextExtractor().ExtractAsync(stream, "wording.pdf", default);

        Assert.Equal("Covered perils include fire, flood, and explosion.\nA second nearby line.\n\nA separate paragraph.", doc.FullText);
        Assert.Equal(1, Assert.Single(doc.Sections).Page);
        Assert.Equal(doc.FullText, Assert.Single(new StructuralChunkingStrategy().Chunk(doc)).Content);
    }

    [Fact]
    public async Task PdfPageBoundariesRetainHeadingAndCiteActualTextPage()
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var one = builder.AddPage(PageSize.A4);
        one.AddText("Exclusions", 12, new PdfPoint(60, 700), font);
        one.AddText("Page one exclusion.", 12, new PdfPoint(60, 680), font);
        var two = builder.AddPage(PageSize.A4);
        two.AddText("Page two exclusion.", 12, new PdfPoint(60, 700), font);
        using var stream = new MemoryStream(builder.Build());
        var doc = await new PdfTextExtractor().ExtractAsync(stream, "wording.pdf", default);
        var chunks = new StructuralChunkingStrategy().Chunk(doc);

        Assert.Collection(chunks,
            c => { Assert.Equal(1, c.Page); Assert.Equal("Exclusions", c.Section); Assert.Equal("Page one exclusion.", c.Content); },
            c => { Assert.Equal(2, c.Page); Assert.Equal("Exclusions", c.Section); Assert.Equal("Page two exclusion.", c.Content); });
    }

    [Fact]
    public async Task DocxKeepsParagraphsTabsAndManualLineBreaks()
    {
        const string xml = """
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>
                <w:p><w:r><w:t>First</w:t><w:tab/><w:t>paragraph</w:t><w:br/><w:t>second line.</w:t></w:r></w:p>
                <w:p/>
                <w:p><w:r><w:t>Next paragraph.</w:t></w:r></w:p>
              </w:body>
            </w:document>
            """;
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(archive.CreateEntry("word/document.xml").Open());
            await writer.WriteAsync(xml);
        }
        stream.Position = 0;
        var doc = await new DocxTextExtractor().ExtractAsync(stream, "wording.docx", default);
        Assert.Equal("First paragraph\nsecond line.\n\nNext paragraph.", doc.FullText);
        Assert.Equal(doc.FullText, Assert.Single(new StructuralChunkingStrategy().Chunk(doc)).Content);
    }

    [Fact]
    public async Task MarkdownKeepsParagraphsAndNormalizesLineEndings()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("# Limits of Liability\r\nFirst\tline.\r\n\r\nSecond\u00a0paragraph.\rThird line."));
        var doc = await new MarkdownTextExtractor().ExtractAsync(stream, "wording.md", default);
        var chunk = Assert.Single(new StructuralChunkingStrategy().Chunk(doc));
        Assert.Equal("Limits of Liability", chunk.Section);
        Assert.Equal("First line.\n\nSecond paragraph.\nThird line.", chunk.Content);
        Assert.Null(chunk.Page);
    }

    [Fact]
    public void SplitPrefersParagraphBeforeSentenceOrWord()
    {
        var first = string.Join(" ", Enumerable.Repeat("coverage", 75)) + ".";
        var second = string.Join(" ", Enumerable.Repeat("condition", 60)) + ".";
        var chunks = Chunk(first + "\n\n" + second);

        Assert.Collection(chunks, c => Assert.Equal(first, c.Content), c => Assert.Equal(second, c.Content));
        Assert.All(chunks, c => Assert.Equal(7, c.Page));
    }

    [Fact]
    public void SplitPrefersSentenceThenLineAndWordBoundaries()
    {
        var sentence = new string('a', 599) + ".";
        Assert.Equal(sentence, Chunk(sentence + " " + new string('b', 600))[0].Content);
        var line = new string('a', 600);
        Assert.Equal(line, Chunk(line + "\n" + new string('b', 600))[0].Content);
        Assert.Equal(line, Chunk(line + " " + new string('b', 600))[0].Content);
    }

    [Theory]
    [InlineData(1000, 1)]
    [InlineData(1001, 2)]
    [InlineData(5000, 5)]
    public void OversizedUnbrokenTokenHasHardCeiling(int length, int count)
    {
        var text = new string('x', length);
        var chunks = Chunk(text);
        Assert.Equal(count, chunks.Count);
        Assert.Equal(text, string.Concat(chunks.Select(c => c.Content)));
        Assert.All(chunks, c => Assert.InRange(c.Content.Length, 1, 1000));
    }

    [Fact]
    public void HardSplitDoesNotBreakSurrogatePair()
    {
        var text = new string('x', 999) + "😀" + new string('y', 4);
        var chunks = Chunk(text);
        Assert.Equal(999, chunks[0].Content.Length);
        Assert.StartsWith("😀", chunks[1].Content);
        Assert.Equal(text, string.Concat(chunks.Select(c => c.Content)));
    }

    [Fact]
    public void FiveThousandCharacterTablePreservesRowsAndPage()
    {
        var row = "schedule description " + new string('z', 78);
        var text = string.Join("\n", Enumerable.Repeat(row, 50)) + "\n";
        Assert.Equal(5000, text.Length);
        var chunks = Chunk(text);
        Assert.Equal(text.TrimEnd(), string.Join("\n", chunks.Select(c => c.Content)));
        Assert.All(chunks, c => { Assert.InRange(c.Content.Length, 1, 1000); Assert.Equal(7, c.Page); });
    }

    [Fact]
    public void PageWithOnlyHeadingRetainsItButEmitsNoPhantomChunk()
    {
        var doc = new ExtractedDocument("", [
            new("page", "", 1, "# Covered Perils ###\n\n###\n1. :"),
            new("page", "", 2, new string('a', 1001)),
            new("page", "", 3, "  \n\n"),
            new("page", "", 4, "Actual page four text."),
            new("page", "", 5, "# Exclusions")
        ]);
        var chunks = new StructuralChunkingStrategy().Chunk(doc);
        Assert.Equal(new int?[] { 2, 2, 4 }, chunks.Select(c => c.Page));
        Assert.All(chunks, c => Assert.Equal("Covered Perils", c.Section));
        Assert.Equal("Actual page four text.", chunks[2].Content);
    }

    private static IReadOnlyList<IngestedChunkPayload> Chunk(string text) =>
        new StructuralChunkingStrategy().Chunk(new ExtractedDocument(text, [new("page", "", 7, text)]));
}
