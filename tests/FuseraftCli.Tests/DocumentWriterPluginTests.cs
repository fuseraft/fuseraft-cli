using System.Text.Json;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Infrastructure.Util;

namespace FuseraftCli.Tests;

public sealed class DocumentWriterPluginTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft_doc_writer_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<(string Tool, string Path, string Old, string New)> _asked = [];

    public DocumentWriterPluginTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private DocumentWriterPlugin Plugin(bool approve = true, IReadOnlyList<string>? deny = null) =>
        new(_root, approveWrite: (tool, path, old, @new) =>
        {
            _asked.Add((tool, path, old, @new));
            return Task.FromResult(approve);
        }, denyPatterns: deny);

    [Fact]
    public void ToolNames_HaveNoPrefix() =>
        Assert.Equal(["write_docx", "write_pptx", "write_xlsx"],
            PluginRegistry.DescribeTools(typeof(DocumentWriterPlugin)).Select(t => t.Name).Order());

    [Fact]
    public async Task WriteDocx_WritesTheFile_AndAsksWithItsText()
    {
        var result = await Plugin().WriteDocx("out/report.docx", "# Title\n\nBody text.");

        var path = Path.Combine(_root, "out", "report.docx");
        Assert.Contains("Wrote", result);
        Assert.Contains("DOCX", result);
        Assert.True(File.Exists(path));
        var asked = Assert.Single(_asked);
        Assert.Equal(("write_docx", path, ""), (asked.Tool, asked.Path, asked.Old));
        Assert.Contains("Body text.", asked.New);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "out"), "*.tmp"));
    }

    [Fact]
    public async Task Overwrite_ShowsTheOldDocumentsText()
    {
        await Plugin().WriteDocx("a.docx", "First version.");
        await Plugin().WriteDocx("a.docx", "Second version.");

        Assert.Equal("First version.", _asked[1].Old);
        Assert.Contains("Second version.", DocumentTextExtractor.Extract(Path.Combine(_root, "a.docx")).Text);
    }

    [Fact]
    public async Task Declined_WritesNothing()
    {
        var result = await Plugin(approve: false).WritePptx("deck.pptx", [new PptxSlide("Hello")]);

        Assert.Contains("blocked by user", result);
        Assert.False(File.Exists(Path.Combine(_root, "deck.pptx")));
    }

    [Fact]
    public async Task OutsideTheSandbox_IsDenied_WithoutAsking()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"fuseraft_outside_{Guid.NewGuid():N}.docx");

        var result = await Plugin().WriteDocx(outside, "x");

        Assert.Contains("outside the configured sandbox", result);
        Assert.Empty(_asked);
        Assert.False(File.Exists(outside));
    }

    [Fact]
    public async Task ADenyRule_StopsTheWrite()
    {
        var result = await Plugin(deny: ["secrets/**"]).WriteDocx("secrets/notes.docx", "x");

        Assert.Contains("DENIED", result);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task TheWrongExtension_IsAnError()
    {
        var result = await Plugin().WriteXlsx("data.csv", [new XlsxSheet("S", [])]);

        Assert.Contains("doesn't end in .xlsx", result);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task ABadWorkbook_IsAnError_BeforeAsking()
    {
        var result = await Plugin().WriteXlsx("data.xlsx", [new XlsxSheet("a:b", [])]);

        Assert.Contains("isn't allowed", result);
        Assert.Empty(_asked);
    }

    private static int ImageCount(string docx)
    {
        using var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(docx, false);
        return doc.MainDocumentPart!.ImageParts.Count();
    }

    [Fact]
    public async Task WriteDocx_EmbedsAnImage_FromTheWorkingFolder_OrTheDocumentsFolder()
    {
        Directory.CreateDirectory(Path.Combine(_root, "charts"));
        Directory.CreateDirectory(Path.Combine(_root, "out"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "charts", "sales.png"), OfficeDocumentWriterTests.TinyPng);
        await File.WriteAllBytesAsync(Path.Combine(_root, "out", "logo.png"), OfficeDocumentWriterTests.TinyPng);

        var result = await Plugin().WriteDocx("out/report.docx", "![Sales](charts/sales.png)\n\n![Logo](logo.png)");

        Assert.Contains("Wrote", result);
        Assert.Equal(2, ImageCount(Path.Combine(_root, "out", "report.docx")));
    }

    [Fact]
    public async Task WriteDocx_AMissingImage_IsAnError_BeforeAsking()
    {
        var result = await Plugin().WriteDocx("r.docx", "![Chart](chart.png)");

        Assert.Contains("wasn't found", result);
        Assert.Empty(_asked);
        Assert.False(File.Exists(Path.Combine(_root, "r.docx")));
    }

    [Fact]
    public async Task WriteDocx_AFileThatIsNotAnImage_IsAnError()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "fake.png"), "not a picture");

        var result = await Plugin().WriteDocx("r.docx", "![x](fake.png)");

        Assert.Contains("isn't a PNG", result);
        Assert.Empty(_asked);
    }

    [Theory]
    [InlineData("https://example.com/chart.png")]
    [InlineData("data:image/png;base64,AAAA")]
    public async Task WriteDocx_AWebImage_IsNotFetched(string source)
    {
        var result = await Plugin().WriteDocx("r.docx", $"![x]({source})");

        Assert.Contains("only embeds image files from the workspace", result);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task WriteDocx_AnImageOutsideTheSandbox_IsDenied()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"fuseraft_outside_{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(outside, OfficeDocumentWriterTests.TinyPng);
        try
        {
            var result = await Plugin().WriteDocx("r.docx", $"![x]({outside})");

            Assert.Contains("outside the configured sandbox", result);
            Assert.Empty(_asked);
        }
        finally { File.Delete(outside); }
    }

    [Fact]
    public async Task WriteDocx_ADenyRule_CoversImagesToo()
    {
        Directory.CreateDirectory(Path.Combine(_root, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "secrets", "id.png"), OfficeDocumentWriterTests.TinyPng);

        var result = await Plugin(deny: ["secrets/**"]).WriteDocx("r.docx", "![x](secrets/id.png)");

        Assert.Contains("DENIED", result);
        Assert.Empty(_asked);
    }

    [Fact]
    public async Task WritePptx_EmbedsSlideImages_AndChecksThemLikeAnyRead()
    {
        Directory.CreateDirectory(Path.Combine(_root, "secrets"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "chart.png"), OfficeDocumentWriterTests.TinyPng);
        await File.WriteAllBytesAsync(Path.Combine(_root, "secrets", "id.png"), OfficeDocumentWriterTests.TinyPng);

        var ok = await Plugin(deny: ["secrets/**"]).WritePptx("deck.pptx", [new PptxSlide("Chart", Image: "chart.png", Caption: "Sales")]);
        var denied = await Plugin(deny: ["secrets/**"]).WritePptx("deck2.pptx", [new PptxSlide("Id", Image: "secrets/id.png")]);
        var missing = await Plugin().WritePptx("deck3.pptx", [new PptxSlide("Gone", Image: "gone.png")]);
        var web = await Plugin().WritePptx("deck4.pptx", [new PptxSlide("Web", Image: "https://example.com/a.png")]);

        Assert.Contains("1 image(s)", ok);
        Assert.Contains("[image: chart.png — Sales]", _asked[0].New);
        Assert.Contains("DENIED", denied);
        Assert.Contains("wasn't found", missing);
        Assert.Contains("write_pptx only embeds image files", web);
        Assert.Single(_asked);
    }

    [Fact]
    public async Task WriteXlsx_AsksWithTheRowsAsText()
    {
        List<JsonElement> row = [JsonSerializer.SerializeToElement("Total"), JsonSerializer.SerializeToElement(42)];

        var result = await Plugin().WriteXlsx("t.xlsx", [new XlsxSheet("Sum", [row])]);

        Assert.Contains("XLSX", result);
        Assert.Contains("Total | 42", Assert.Single(_asked).New);
    }
}
