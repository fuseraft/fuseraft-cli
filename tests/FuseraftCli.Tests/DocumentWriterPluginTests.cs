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

    [Fact]
    public async Task WriteXlsx_AsksWithTheRowsAsText()
    {
        List<JsonElement> row = [JsonSerializer.SerializeToElement("Total"), JsonSerializer.SerializeToElement(42)];

        var result = await Plugin().WriteXlsx("t.xlsx", [new XlsxSheet("Sum", [row])]);

        Assert.Contains("XLSX", result);
        Assert.Contains("Total | 42", Assert.Single(_asked).New);
    }
}
