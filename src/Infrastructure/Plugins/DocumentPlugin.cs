using System.ComponentModel;
using fuseraft.Core;
using fuseraft.Infrastructure;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Reads documents as plain text: PDF, Office, OpenDocument, email, RTF, HTML and CSV.
/// All operations are read-only. Path arguments are sandbox-checked when a
/// sandbox root is configured, and checked against the FileSystem deny rules when
/// <c>denyPatterns</c> are supplied: a configured <c>Deny: ["secrets/**"]</c> that covers
/// <c>secrets/passwords.xlsx</c> must stop <c>get_sheet</c> as surely as it stops <c>read_file</c>.
/// </summary>
public sealed class DocumentPlugin(string? sandboxRoot = null, IReadOnlyList<string>? denyPatterns = null)
{
    private readonly string? _sandboxRoot = sandboxRoot is not null
        ? FuseraftPaths.ExpandPath(sandboxRoot)
        : null;

    private readonly Microsoft.Extensions.FileSystemGlobbing.Matcher? _denyMatcher =
        FileSystemSandbox.BuildDenyMatcher(denyPatterns);

    [Description("Extract plain text from a document: PDF, Word, Excel, PowerPoint, OpenDocument (.odt, .ods, .odp), email " +
                 "(.eml, Outlook .msg, with its attachments' text), RTF, HTML, or CSV/TSV (row and column counts and the first " +
                 "rows). A scanned PDF page has no text: inspect_file shows it as a picture.")]
    public string ExtractText([Description("Path to the document.")] string path)
    {
        var denial = ResolveSafe(path, out var resolved);
        if (denial is not null) return denial;
        if (!File.Exists(resolved)) return PluginResult.Error($"File not found: {resolved}");
        if (!DocumentTextExtractor.IsSupported(resolved, includeTextFormats: true))
            return PluginResult.Error(
                $"Unsupported format '{Path.GetExtension(resolved)}'. " +
                $"Supported: {DocumentTextExtractor.SupportedList}");

        try
        {
            var (text, info) = DocumentTextExtractor.Extract(resolved);
            return string.IsNullOrWhiteSpace(text)
                ? PluginResult.Info($"{info} — no text content found.")
                : $"[{info}]\n\n{text}";
        }
        catch (Exception ex)
        {
            return PluginResult.Error($"Extraction failed: {ex.Message}");
        }
    }

    [Description("Get format and size metadata for a document: any format extract_text reads.")]
    public string GetInfo([Description("Path to the document.")] string path)
    {
        var denial = ResolveSafe(path, out var resolved);
        if (denial is not null) return denial;
        if (!File.Exists(resolved)) return PluginResult.Error($"File not found: {resolved}");
        if (!DocumentTextExtractor.IsSupported(resolved, includeTextFormats: true))
            return PluginResult.Error(
                $"Unsupported format '{Path.GetExtension(resolved)}'. " +
                $"Supported: {DocumentTextExtractor.SupportedList}");

        try
        {
            var fi            = new FileInfo(resolved);
            var (text, info)  = DocumentTextExtractor.Extract(resolved);
            var charCount     = text.Length;
            return $"{info}\nFile size: {FormatSize(fi.Length)}\n" +
                   $"Extracted text: ~{charCount:N0} characters (~{TokenEstimator.EstimateTokens(charCount):N0} tokens)";
        }
        catch (Exception ex)
        {
            return PluginResult.Error($"Could not read document metadata: {ex.Message}");
        }
    }

    [Description("List sheet names in an Excel file (.xlsx).")]
    public string ListSheets([Description("Path to the .xlsx file.")] string path)
    {
        var denial = ResolveSafe(path, out var resolved);
        if (denial is not null) return denial;
        if (!File.Exists(resolved)) return PluginResult.Error($"File not found: {resolved}");

        var ext = Path.GetExtension(resolved).ToLowerInvariant();
        if (ext != ".xlsx")
            return PluginResult.Error($"list_sheets only works on .xlsx files, not '{ext}'.");

        try
        {
            var sheets = DocumentTextExtractor.ListSheets(resolved);
            return sheets.Count == 0
                ? PluginResult.Info("No sheets found.")
                : string.Join("\n", sheets.Select((s, i) => $"{i + 1}. {s}"));
        }
        catch (Exception ex)
        {
            return PluginResult.Error($"Could not read sheet list: {ex.Message}");
        }
    }

    [Description("Read rows of an Excel sheet (.xlsx) or a CSV/TSV file as a pipe-delimited table. Page through a large one " +
                 "with startRow and maxRows.")]
    public string GetSheet(
        [Description("Path to the .xlsx, .csv or .tsv file.")] string path,
        [Description("Sheet name; leave it empty for the first sheet, and for a CSV.")] string sheetName = "",
        [Description("Maximum rows to return (0 = all).")] int maxRows = 0,
        [Description("First row to return, counting from 1.")] int startRow = 1)
    {
        var denial = ResolveSafe(path, out var resolved);
        if (denial is not null) return denial;
        if (!File.Exists(resolved)) return PluginResult.Error($"File not found: {resolved}");

        var ext = Path.GetExtension(resolved).ToLowerInvariant();
        if (ext is not (".xlsx" or ".csv" or ".tsv"))
            return PluginResult.Error($"get_sheet only works on .xlsx, .csv and .tsv files, not '{ext}'.");

        var label = ext == ".xlsx" ? $"Sheet: {(string.IsNullOrWhiteSpace(sheetName) ? "(first)" : sheetName)}" : Path.GetFileName(resolved);
        try
        {
            var (text, rowCount, total) = DocumentTextExtractor.ExtractRows(resolved, sheetName ?? "", maxRows, startRow);
            if (string.IsNullOrWhiteSpace(text))
                return PluginResult.Info(total == 0 ? $"{label} is empty." : $"{label} has {total:N0} row(s); none from row {startRow}.");
            var first = Math.Max(1, startRow);
            var range = rowCount == total ? $"{total:N0} row(s)" : $"rows {first:N0}–{first + rowCount - 1:N0} of {total:N0}";
            return $"[{label} — {range}]\n\n{text}";
        }
        catch (KeyNotFoundException ex)
        {
            return PluginResult.Error(ex.Message);
        }
        catch (Exception ex)
        {
            return PluginResult.Error($"Could not read {label}: {ex.Message}");
        }
    }

    private string? ResolveSafe(string path, out string resolved)
    {
        var expanded = ProcessHelper.ExpandHome(path);
        resolved = _sandboxRoot is not null && !Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded, _sandboxRoot)
            : Path.GetFullPath(expanded);

        // Checked before the sandbox test, as in FileSystemSandbox.ResolveSafe: a deny rule is an
        // explicit "never", whether or not the file is inside the sandbox.
        if (FileSystemSandbox.MatchesDenyRule(_denyMatcher, resolved, _sandboxRoot))
            return FileSystemSandbox.DenyRuleDenial(resolved);

        if (_sandboxRoot is null) return null;

        var sandboxPrefix = _sandboxRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var resolvedCheck = resolved.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison    = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var fuseraftPrefix = FuseraftPaths.ExpandPath("~/.fuseraft").TrimEnd(Path.DirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;

        return resolvedCheck.StartsWith(sandboxPrefix, comparison)
            || resolvedCheck.StartsWith(fuseraftPrefix, comparison)
            ? null
            : PluginResult.Denied($"Path '{resolved}' is outside the configured sandbox '{_sandboxRoot}'.");
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1_024         => $"{bytes} B",
        < 1_048_576     => $"{bytes / 1_024.0:F1} KB",
        < 1_073_741_824 => $"{bytes / 1_048_576.0:F1} MB",
        _               => $"{bytes / 1_073_741_824.0:F1} GB",
    };
}
