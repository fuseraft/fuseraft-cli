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

    private const long MaxImageBytes = 25 * 1024 * 1024;

    [Description(
        "Write a Word document (.docx) from Markdown. Supports # headings, paragraphs, **bold**, *italic*, `code`, " +
        "[links](https://…), - bullets and 1. numbered lists (indent two spaces to nest), > quotes, | tables | with a " +
        "|---| header separator, ``` code blocks, --- rules, and images: ![alt text](charts/sales.png \"Optional caption\") " +
        "on its own line is centered with its caption below, and inside a sentence sits in the text. Add {width=50%}, " +
        "{width=3in} or {width=8cm} right after an image to size it; without one it keeps its own size, at most the page's " +
        "width and 4.5in tall. Images are PNG, JPEG, GIF or BMP files in the workspace. Replaces the file if it exists.")]
    public async Task<string> WriteDocx(
        [Description("Path of the .docx to write.")] string path,
        [Description("The document's content as Markdown.")] string markdown)
    {
        markdown ??= string.Empty;
        var images = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var documentDir = Path.GetDirectoryName(FileSystemSandbox.ResolveAgainstRoot(path ?? string.Empty, _sandboxRoot));
        foreach (var source in OfficeDocumentWriter.ImageSources(markdown))
        {
            var (error, bytes) = await LoadImageAsync(source, documentDir, "write_docx");
            if (error is not null) return error;
            images[source] = bytes!;
        }
        return await WriteAsync("write_docx", path!, ".docx", markdown,
            stream => OfficeDocumentWriter.WriteDocx(stream, markdown, images));
    }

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
        "Give a slide an image (a PNG, JPEG, GIF or BMP file in the workspace) to show it beside the bullets, or large under " +
        "the title when the slide has none, with an optional caption below it. Keep slides to about six short bullets. " +
        "Replaces the file if it exists.")]
    public async Task<string> WritePptx(
        [Description("Path of the .pptx to write.")] string path,
        [Description("The slides, in order: {title, bullets?, subtitle?, image?, caption?}.")] List<PptxSlide> slides)
    {
        slides ??= [];
        var images = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var documentDir = Path.GetDirectoryName(FileSystemSandbox.ResolveAgainstRoot(path ?? string.Empty, _sandboxRoot));
        foreach (var source in slides.Select(s => s.Image).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal))
        {
            var (error, bytes) = await LoadImageAsync(source!, documentDir, "write_pptx");
            if (error is not null) return error;
            images[source!] = bytes!;
        }
        return await WriteAsync("write_pptx", path!, ".pptx", OfficeDocumentWriter.PreviewPptx(slides),
            stream => OfficeDocumentWriter.WritePptx(stream, slides, images));
    }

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

    // A relative image path is tried from the working folder, then from the document's folder, as Markdown would have it.
    private async Task<(string? Error, byte[]? Bytes)> LoadImageAsync(string source, string? documentDir, string tool)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "data")
            return (PluginResult.Error($"Image '{source}' isn't a file: {tool} only embeds image files from the workspace."), null);

        var candidates = new List<string> { Uri.UnescapeDataString(source) };
        if (!Path.IsPathRooted(candidates[0]) && documentDir is not null)
            candidates.Add(Path.Combine(documentDir, candidates[0]));

        string? firstDenial = null;
        foreach (var candidate in candidates)
        {
            var denial = FileSystemSandbox.ResolveSafe(candidate, _sandboxRoot, [], _includedRoots.Snapshot(), out var resolved, _denyMatcher);
            if (denial is not null) { firstDenial ??= denial; continue; }
            if (File.Exists(resolved)) return await ReadImageAsync(source, resolved);
        }

        if (firstDenial is not null)
        {
            var resolved = FileSystemSandbox.ResolveAgainstRoot(candidates[0], _sandboxRoot);
            var escalated = await _includedRoots.DenyOrEscalateAsync(firstDenial, resolved, tool, approveAction);
            if (escalated is not null) return (escalated, null);
            if (File.Exists(resolved)) return await ReadImageAsync(source, resolved);
        }
        return (PluginResult.Error($"Image '{source}' wasn't found. Give its path from the working folder or from the document's folder."), null);
    }

    private static async Task<(string? Error, byte[]? Bytes)> ReadImageAsync(string source, string resolved) =>
        new FileInfo(resolved).Length > MaxImageBytes
            ? (PluginResult.Error($"Image '{source}' is over {MaxImageBytes / (1024 * 1024)} MB."), null)
            : (null, await File.ReadAllBytesAsync(resolved));

    private static string ExistingText(string resolved)
    {
        if (!File.Exists(resolved)) return string.Empty;
        try { return DocumentTextExtractor.Extract(resolved).Text; }
        catch { return "(the existing file couldn't be read as a document)"; }
    }
}
