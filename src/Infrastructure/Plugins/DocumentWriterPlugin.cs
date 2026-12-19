using fuseraft.Core;
using System.ComponentModel;
using fuseraft.Infrastructure.Util;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Writes Word, Excel and PowerPoint files (<c>write_docx</c>, <c>write_xlsx</c>, <c>write_pptx</c>). Paths are checked like
/// <c>write_file</c>'s, and each write goes through the same approval, showing the document's text before and after.
/// Chat-only for now: it isn't in a team file's tool groups, so it is outside <c>ChangeTracker</c>'s reach.
/// </summary>
public sealed class DocumentWriterPlugin(
    string? sandboxRoot = null,
    Func<string, string, Task<bool>>? approveAction = null,
    Func<string, string, string, string, Task<bool>>? approveWrite = null,
    IncludedRootsState? includedRoots = null,
    IReadOnlyList<string>? denyPatterns = null)
{
    private readonly string? _sandboxRoot = sandboxRoot is not null ? FuseraftPaths.ExpandPath(sandboxRoot) : null;
    private readonly IncludedRootsState _includedRoots = includedRoots ?? IncludedRootsState.Empty;
    private readonly Microsoft.Extensions.FileSystemGlobbing.Matcher? _denyMatcher = FileSystemSandbox.BuildDenyMatcher(denyPatterns);

    [Description(
        "Write a Word document (.docx) from Markdown. Supports # headings, paragraphs, **bold**, *italic*, `code`, " +
        "[links](https://…), - bullets and 1. numbered lists (indent two spaces to nest), > quotes, | tables | with a " +
        "|---| header separator, ``` code blocks and --- rules. Replaces the file if it exists.")]
    public Task<string> WriteDocx(
        [Description("Path of the .docx to write.")] string path,
        [Description("The document's content as Markdown.")] string markdown) =>
        WriteAsync("write_docx", path, ".docx", markdown,
            stream => OfficeDocumentWriter.WriteDocx(stream, markdown));

    [Description(
        "Write an Excel workbook (.xlsx). Each sheet is a name and its rows, each row a list of cells. Give numbers as " +
        "JSON numbers and dates as \"2026-03-31\"; a string starting with = is a formula (\"=SUM(D2:D9)\"). Set formats, " +
        "one per column, so numbers show right: currency (or currency:€, currency:£), percent (0.125 shows 12.5%), number, " +
        "integer, date, text (kept exactly as typed, for IDs and codes) or general. The first row is a bold, frozen header " +
        "unless header is false. Replaces the file if it exists.")]
    public Task<string> WriteXlsx(
        [Description("Path of the .xlsx to write.")] string path,
        [Description("The sheets, in order: {name, rows, header?, formats?}.")] List<XlsxSheet> sheets) =>
        WriteAsync("write_xlsx", path, ".xlsx", OfficeDocumentWriter.PreviewXlsx(sheets ?? []),
            stream => OfficeDocumentWriter.WriteXlsx(stream, sheets ?? []));

    [Description(
        "Write a 16:9 PowerPoint deck (.pptx). Each slide has a title and bullets; a slide with no bullets is a title slide " +
        "that shows its subtitle under the title. Start a bullet with two spaces to nest it; **bold** works inside one. " +
        "Keep slides to about six short bullets. Replaces the file if it exists.")]
    public Task<string> WritePptx(
        [Description("Path of the .pptx to write.")] string path,
        [Description("The slides, in order: {title, bullets?, subtitle?}.")] List<PptxSlide> slides) =>
        WriteAsync("write_pptx", path, ".pptx", OfficeDocumentWriter.PreviewPptx(slides ?? []),
            stream => OfficeDocumentWriter.WritePptx(stream, slides ?? []));

    private async Task<string> WriteAsync(string tool, string path, string extension, string preview, Action<Stream> build)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\n') || path.Contains('\r'))
            return PluginResult.Error("Give the file's path as 'path', on one line.");
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
            return PluginResult.Error($"{tool} writes {extension} files; '{Path.GetFileName(path)}' doesn't end in {extension}.");

        var denial = FileSystemSandbox.ResolveSafe(path, _sandboxRoot, [], _includedRoots.Snapshot(), out var resolved, _denyMatcher);
        denial = await _includedRoots.DenyOrEscalateAsync(denial, resolved, tool, approveAction);
        if (denial is not null) return denial;

        byte[] bytes;
        try
        {
            using var buffer = new MemoryStream();
            build(buffer);
            bytes = buffer.ToArray();
        }
        catch (ArgumentException ex)
        {
            return PluginResult.Error(ex.Message);
        }

        if (approveWrite is not null && !await approveWrite(tool, resolved, ExistingText(resolved), preview))
            return PluginResult.Denied("File write blocked by user.");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(resolved)!);
            var temp = Path.Combine(Path.GetDirectoryName(resolved)!, $".{Path.GetFileName(resolved)}.{Guid.NewGuid():N}.tmp");
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, resolved, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return PluginResult.Error($"Could not write {resolved}: {ex.Message}");
        }

        var (_, info) = DocumentTextExtractor.Extract(resolved);
        return $"Wrote {resolved} ({info}).";
    }

    private static string ExistingText(string resolved)
    {
        if (!File.Exists(resolved)) return string.Empty;
        try { return DocumentTextExtractor.Extract(resolved).Text; }
        catch { return "(the existing file couldn't be read as a document)"; }
    }
}
