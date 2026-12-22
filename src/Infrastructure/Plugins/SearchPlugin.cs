using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.FileSystemGlobbing;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using fuseraft.Core;
using fuseraft.Infrastructure.Tools;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Gives agents the ability to explore a codebase or directory tree: search file contents
/// by pattern, and locate symbol definitions and usages (classes, functions, interfaces, etc.).
/// Finding files by name is <see cref="FileSystemPlugin.ListFiles"/> — kept in FileSystem
/// rather than duplicated here so it shares <see cref="FileSystemManagementOps"/>'s tool surface.
///
/// <para>
/// Sandboxed the same way <see cref="FileSystemPlugin"/> is (constrained to <c>sandboxRoot</c>
/// plus any <c>includedRoots</c>) — a bare <c>SearchPlugin()</c> with no arguments is fully
/// unsandboxed, matching how every other plugin here treats an absent sandbox root.
/// </para>
/// </summary>
public sealed class SearchPlugin
{
    private readonly string? _sandboxRoot;
    private readonly IncludedRootsState _includedRoots;
    private readonly Matcher? _denyMatcher;

    /// <param name="denyPatterns">
    /// The same FileSystem deny globs the FileSystem plugin enforces (<c>.env</c>, credentials
    /// files, configured <c>Deny</c> entries). A file that matches is skipped by every search, so a
    /// query for a secret's name or value can't surface a line of a file that <c>read_file</c> would
    /// refuse to open.
    /// </param>
    public SearchPlugin(string? sandboxRoot = null, IncludedRootsState? includedRoots = null, IReadOnlyList<string>? denyPatterns = null)
    {
        _sandboxRoot   = sandboxRoot is not null ? FuseraftPaths.ExpandPath(sandboxRoot) : null;
        _includedRoots = includedRoots ?? IncludedRootsState.Empty;
        _denyMatcher   = FileSystemSandbox.BuildDenyMatcher(denyPatterns);
    }

    // True for files the search must not read or report: build/VCS noise (DirectoryFilters) and
    // anything a FileSystem deny rule protects.
    private bool IsSkipped(string file, string searchRoot) =>
        DirectoryFilters.IsExcluded(file, searchRoot)
        || FileSystemSandbox.MatchesDenyRule(_denyMatcher, file, _sandboxRoot);

    // A search reads files it found itself, so each needs read_file's answer to where it really leads: a link can
    // point out of the sandbox or at a deny-ruled file. Only links, and what's under a linked directory, pay for
    // the full check; realDirs remembers each directory for the rest of the walk.
    private bool LeadsSomewhereForbidden(string file, IReadOnlyList<string> includedRoots, Dictionary<string, bool> realDirs)
    {
        var dir = Path.GetDirectoryName(file) ?? file;
        if (!realDirs.TryGetValue(dir, out var dirIsReal))
            realDirs[dir] = dirIsReal = FileSystemSandbox.TryGetRealPath(dir, out var real) && real == dir;
        if (dirIsReal && !FileSystemSandbox.IsLink(file)) return false;
        return FileSystemSandbox.ResolveSafe(file, _sandboxRoot, [], includedRoots, out _, _denyMatcher) is not null;
    }

    // Compiled Regex instances are expensive to create and are safe to share across calls.
    // Keyed by (pattern, options) so different case-sensitivity settings stay independent.
    private static readonly ConcurrentDictionary<(string Pattern, RegexOptions Options), Regex> RegexCache = new();

    private static Regex GetOrCreateRegex(string pattern, RegexOptions options) =>
        RegexCache.GetOrAdd((pattern, options), key => new Regex(key.Pattern, key.Options | RegexOptions.Compiled));

    // Language-agnostic definition patterns keyed by common keyword.
    private static readonly (string Keyword, string Pattern)[] SymbolPatterns =
    [
        ("class",     @"(class|record|struct|enum)\s+{0}"),
        ("interface", @"interface\s+{0}"),
        ("function",  @"(function|func|fn|def|sub)\s+{0}"),
        ("method",    @"(public|private|protected|internal|static|async|override|virtual)[\w\s]*\s+{0}\s*[(<]"),
        ("variable",  @"(var|let|const|val)\s+{0}\s*[=:]"),
    ];

    // Shared by all three search entry points below: catches the common mistake of passing a
    // directory path as the pattern/symbol argument instead of as 'directory' — easy to do
    // coming from grep-style tools where the first positional argument is the path being
    // searched, not the pattern. Returns an error string when the mistake is detected, or
    // null when the argument looks like a genuine pattern/symbol.
    //
    // Only values that actually look path-shaped (contain '/') are checked. A bare word like
    // "SQLTester" or "Models" is a perfectly good thing to search for even when a directory of
    // that name sits in the working directory — the model is usually hunting for references to
    // the project or folder it just found — so rejecting it made the search unusable for exactly
    // that question. A genuinely transposed path still reads as "src/Models" or "./Config".
    private static string? CheckArgumentTransposition(string value, string argDescription, string paramName, string toolName)
    {
        if (!string.IsNullOrEmpty(value) &&
            Regex.IsMatch(value, @"^[\w./-]+/?$") &&
            value.Contains('/') &&
            Directory.Exists(value))
            return PluginResult.Error(
                $"'{value}' looks like a directory path, not a {argDescription}. " +
                $"Did you mean: {toolName}({paramName}: \"<pattern>\", directory: \"{value}\")?");
        return null;
    }

    // Appended to a "no results" message so a miss reads as "not found in what I searched"
    // rather than "doesn't exist anywhere" — common dependency directories are skipped by
    // default during an unscoped walk, which otherwise looks identical to a genuine absence.
    private const string ScopeNote =
        " Common dependency directories (node_modules, .nuget, packages, vendor, bin, obj, .venv, __pycache__) " +
        "are skipped by default — point 'directory' directly at one of those if the target lives in a dependency.";

    private static bool TryReadLines(string file, out string[] lines)
    {
        lines = [];
        if (BinaryFileSniffer.LooksBinary(file)) return false;
        try
        {
            lines = File.ReadAllLines(file);
            return true;
        }
        catch { return false; }
    }

    // Prints each match on a line through MatchExcerpt, so a hit deep inside a very long line
    // (one-line XML, a minified bundle) is shown with its surroundings instead of being cut off
    // by a 500-character prefix that doesn't contain it.
    private static List<string> Excerpts(string line, Regex regex) =>
        [.. MatchExcerpt.For(line, regex).Select(e => e.Trim())];

    // The files a search walks: every file under a directory, or just the file itself when the
    // model points 'directory' at one (e.g. directory: "profiles/Vehicle Contracts.xml") — a
    // natural thing to try that used to fail with "Directory not found". Null when the path is
    // neither. The deny rules and build/VCS filters still apply to a single file, judged against
    // its parent directory.
    private IEnumerable<string>? EnumerateTargets(string resolved, string filePattern)
    {
        var includedRoots = _includedRoots.Snapshot();
        var realDirs      = new Dictionary<string, bool>();
        if (File.Exists(resolved))
        {
            var parent = Path.GetDirectoryName(resolved) ?? resolved;
            return IsSkipped(resolved, parent) || LeadsSomewhereForbidden(resolved, includedRoots, realDirs) ? [] : [resolved];
        }

        if (!Directory.Exists(resolved))
            return null;

        var patterns = ExpandFilePattern(filePattern);
        var files = patterns.Count == 1
            ? Directory.EnumerateFiles(resolved, patterns[0], SearchOption.AllDirectories)
            : patterns.SelectMany(p => Directory.EnumerateFiles(resolved, p, SearchOption.AllDirectories)).Distinct(StringComparer.Ordinal);
        return files.Where(f => !IsSkipped(f, resolved) && !LeadsSomewhereForbidden(f, includedRoots, realDirs));
    }

    /// <summary>
    /// The patterns a file filter stands for. <c>Directory.EnumerateFiles</c> knows only <c>*</c> and <c>?</c>, so
    /// <c>*.{cs,md}</c> would match a file literally named that, which is no file: braces and commas
    /// (<c>*.cs,*.md</c>) become one pattern each, and a leading <c>**/</c> is dropped, since every search is recursive.
    /// </summary>
    internal static IReadOnlyList<string> ExpandFilePattern(string filePattern)
    {
        var result = new List<string>();
        foreach (var part in SplitTopLevel(string.IsNullOrWhiteSpace(filePattern) ? "*" : filePattern.Trim()))
            Expand(part.Trim());
        return result.Count == 0 ? ["*"] : result.Distinct(StringComparer.Ordinal).ToList();

        void Expand(string pattern)
        {
            while (pattern.StartsWith("**/", StringComparison.Ordinal) || pattern.StartsWith("**\\", StringComparison.Ordinal)) pattern = pattern[3..];
            if (pattern.Length == 0) return;
            var open = pattern.IndexOf('{');
            var close = open < 0 ? -1 : MatchingBrace(pattern, open);
            if (close < 0)
            {
                result.Add(pattern == "**" ? "*" : pattern);
                return;
            }
            foreach (var choice in SplitTopLevel(pattern[(open + 1)..close]))
                Expand(pattern[..open] + choice + pattern[(close + 1)..]);
        }

        static int MatchingBrace(string s, int open)
        {
            for (int i = open + 1, depth = 1; i < s.Length; i++)
                if (s[i] == '{') depth++;
                else if (s[i] == '}' && --depth == 0) return i;
            return -1;
        }

        static IEnumerable<string> SplitTopLevel(string s)
        {
            var start = 0;
            for (int i = 0, depth = 0; i < s.Length; i++)
            {
                if (s[i] == '{') depth++;
                else if (s[i] == '}') depth--;
                else if (s[i] == ',' && depth == 0) { yield return s[start..i]; start = i + 1; }
            }
            yield return s[start..];
        }
    }

    // Content search

    [Description("Search file contents by text or regex (like grep). 'query' is the pattern, not a path — use 'directory' to scope.")]
    public string SearchContent(
        [Description("Text or regex to search for.")] string query,
        [Description("Root directory, or a single file.")] string directory = ".",
        [Description("File filter, e.g. '*.cs', '*.{cs,md}' or '*.cs,*.md'.")] string filePattern = "*",
        [Description("Max matching lines.")] int maxResults = 100,
        [Description("Case-sensitive search.")] bool caseSensitive = false)
    {
        var transpositionDenial = CheckArgumentTransposition(query, "search pattern", "query", "SearchContent");
        if (transpositionDenial is not null) return transpositionDenial;

        var denial = FileSystemSandbox.ResolveSafe(directory, _sandboxRoot, exemptedPrefixes: [], _includedRoots.Snapshot(), out var resolved);
        if (denial is not null) return denial;

        var targets = EnumerateTargets(resolved, filePattern);
        if (targets is null)
            return PluginResult.Error($"Directory not found: {resolved}");

        // Some models HTML-encode characters in tool arguments (e.g. &lt; for <), but XML
        // files also store "&lt;" literally — match either form.
        var pattern = HtmlEntityArtifacts.MatchEitherForm(query);

        Regex regex;
        try
        {
            var options = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
            regex = GetOrCreateRegex(pattern, options);
        }
        catch (ArgumentException ex)
        {
            return PluginResult.Error($"Invalid regex pattern: {ex.Message}");
        }

        var scanLimit = ToolOutputSpill.ScanLimit(maxResults);
        var sb = new StringBuilder();
        var full = scanLimit > maxResults ? new StringBuilder() : null;
        int totalMatches = 0;
        int filesWithMatches = 0;
        int skippedFiles = 0;
        int searchedFiles = 0;

        foreach (var file in targets)
        {
            if (totalMatches >= scanLimit) break;
            searchedFiles++;

            if (!TryReadLines(file, out var lines)) { skippedFiles++; continue; }  // skip unreadable/binary files

            var fileMatches = new List<(string Text, bool Shown)>();

            for (int i = 0; i < lines.Length && totalMatches < scanLimit; i++)
            {
                var excerpts = Excerpts(lines[i], regex);
                if (excerpts.Count == 0) continue;

                foreach (var excerpt in excerpts)
                    fileMatches.Add(($"  L{i + 1}: {excerpt}", totalMatches < maxResults));
                totalMatches++;
            }

            if (fileMatches.Count == 0) continue;
            if (fileMatches[0].Shown)
            {
                filesWithMatches++;
                sb.AppendLine(file);
                foreach (var match in fileMatches.Where(m => m.Shown))
                    sb.AppendLine(match.Text);
            }
            if (full is not null)
            {
                full.AppendLine(file);
                foreach (var match in fileMatches)
                    full.AppendLine(match.Text);
            }
        }

        if (searchedFiles == 0 && ExpandFilePattern(filePattern) is not ["*"])
            return PluginResult.Info($"No files under {resolved} match the file filter '{filePattern}', so nothing was searched. " +
                                     "Use '*' for every file, or a filter such as '*.cs', '*.{cs,md}' or '*.cs,*.md'.");

        if (totalMatches == 0)
        {
            var noMatchNote = skippedFiles > 0 ? $" ({skippedFiles} unreadable file(s) skipped)" : string.Empty;
            return PluginResult.Info($"No matches found for '{query}' under {resolved}{noMatchNote}.{ScopeNote}");
        }

        var header = $"[RESULTS] {Math.Min(totalMatches, maxResults)} match(es) in {filesWithMatches} file(s)";
        header += ToolOutputSpill.LimitNote("search_content", $"query={query} directory={directory} filePattern={filePattern}",
            totalMatches, maxResults, scanLimit, () => $"[RESULTS] {totalMatches} match(es) for '{query}' under {resolved}\n\n" + full!.ToString().TrimEnd());
        if (skippedFiles > 0)
            header += $" ({skippedFiles} unreadable file(s) skipped)";

        return header + "\n\n" + sb.ToString().TrimEnd();
    }

    // Caller search

    [Description("Find call sites and usages of a symbol across source files.")]
    public string SearchCallers(
        [Description("Symbol name to find usages of.")] string symbol,
        [Description("Root directory, or a single file.")] string directory = ".",
        [Description("File extension filter, e.g. '.cs'.")] string extension = "",
        [Description("Max results.")] int maxResults = 100)
    {
        var transpositionDenial = CheckArgumentTransposition(symbol, "symbol name", "symbol", "SearchCallers");
        if (transpositionDenial is not null) return transpositionDenial;

        var denial = FileSystemSandbox.ResolveSafe(directory, _sandboxRoot, exemptedPrefixes: [], _includedRoots.Snapshot(), out var resolved);
        if (denial is not null) return denial;

        if (!Directory.Exists(resolved) && !File.Exists(resolved))
            return PluginResult.Error($"Directory not found: {resolved}");

        var escapedSymbol = Regex.Escape(symbol);

        // Call-site pattern: symbol used as invocation, constructor, type annotation, or inheritance.
        Regex callSiteRegex;
        try
        {
            callSiteRegex = GetOrCreateRegex(
                $@"\b{escapedSymbol}\s*[(<\.:]|\bnew\s+{escapedSymbol}\b|:\s*{escapedSymbol}\b",
                RegexOptions.IgnoreCase);
        }
        catch (ArgumentException ex)
        {
            return PluginResult.Error($"Could not build caller pattern: {ex.Message}");
        }

        // Exclude definition lines — same patterns used by SearchSymbol — so we return
        // only references, not the declaration of the symbol itself.
        var defPattern = string.Join("|", SymbolPatterns.Select(p => string.Format(p.Pattern, escapedSymbol)));
        Regex? defRegex = null;
        try { defRegex = GetOrCreateRegex(defPattern, RegexOptions.IgnoreCase); }
        catch { /* best-effort; if pattern fails, skip exclusion */ }

        var filePattern = string.IsNullOrWhiteSpace(extension)
            ? "*"
            : $"*{(extension.StartsWith('.') ? extension : '.' + extension)}";

        var scanLimit = ToolOutputSpill.ScanLimit(maxResults);
        var sb = new StringBuilder();
        var full = scanLimit > maxResults ? new StringBuilder() : null;
        int totalMatches = 0;
        int skippedFiles = 0;

        foreach (var file in EnumerateTargets(resolved, filePattern) ?? [])
        {
            if (totalMatches >= scanLimit) break;

            if (!TryReadLines(file, out var lines)) { skippedFiles++; continue; }

            for (int i = 0; i < lines.Length && totalMatches < scanLimit; i++)
            {
                var line = lines[i];
                if (!callSiteRegex.IsMatch(line)) continue;
                if (defRegex?.IsMatch(line) == true) continue;

                foreach (var excerpt in Excerpts(line, callSiteRegex))
                {
                    if (totalMatches < maxResults) sb.AppendLine($"{file}:L{i + 1}  {excerpt}");
                    full?.AppendLine($"{file}:L{i + 1}  {excerpt}");
                }
                totalMatches++;
            }
        }

        if (totalMatches == 0)
        {
            var note = skippedFiles > 0 ? $" ({skippedFiles} unreadable file(s) skipped)" : string.Empty;
            return PluginResult.Info($"No call sites found for '{symbol}' under {resolved}{note}.{ScopeNote}");
        }

        var header = $"[RESULTS] {Math.Min(totalMatches, maxResults)} call site(s) found for '{symbol}'";
        header += ToolOutputSpill.LimitNote("search_callers", $"symbol={symbol} directory={directory}",
            totalMatches, maxResults, scanLimit, () => $"[RESULTS] {totalMatches} call site(s) of '{symbol}' under {resolved}:\n\n" + full!.ToString().TrimEnd());
        if (skippedFiles > 0)
            header += $" ({skippedFiles} unreadable file(s) skipped)";

        return header + ":\n\n" + sb.ToString().TrimEnd();
    }

    // Symbol search

    [Description("Find symbol definitions across source files.")]
    public string SearchSymbol(
        [Description("Symbol name.")] string symbol,
        [Description("Root directory, or a single file.")] string directory = ".",
        [Description("File extension filter, e.g. '.cs'.")] string extension = "",
        [Description("Max results.")] int maxResults = 50)
    {
        var transpositionDenial = CheckArgumentTransposition(symbol, "symbol name", "symbol", "SearchSymbol");
        if (transpositionDenial is not null) return transpositionDenial;

        var denial = FileSystemSandbox.ResolveSafe(directory, _sandboxRoot, exemptedPrefixes: [], _includedRoots.Snapshot(), out var resolved);
        if (denial is not null) return denial;

        if (!Directory.Exists(resolved) && !File.Exists(resolved))
            return PluginResult.Error($"Directory not found: {resolved}");

        // Build a combined pattern that matches any known definition form.
        var escapedSymbol = Regex.Escape(symbol);
        var combined = string.Join("|", SymbolPatterns.Select(p => string.Format(p.Pattern, escapedSymbol)));
        Regex regex;
        try
        {
            regex = GetOrCreateRegex(combined, RegexOptions.IgnoreCase);
        }
        catch (ArgumentException ex)
        {
            return PluginResult.Error($"Could not build symbol pattern: {ex.Message}");
        }

        var filePattern = string.IsNullOrWhiteSpace(extension)
            ? "*"
            : $"*{(extension.StartsWith('.') ? extension : '.' + extension)}";

        var scanLimit = ToolOutputSpill.ScanLimit(maxResults);
        var sb = new StringBuilder();
        var full = scanLimit > maxResults ? new StringBuilder() : null;
        int totalMatches = 0;
        int skippedFiles = 0;

        foreach (var file in EnumerateTargets(resolved, filePattern) ?? [])
        {
            if (totalMatches >= scanLimit) break;

            if (!TryReadLines(file, out var lines)) { skippedFiles++; continue; }

            for (int i = 0; i < lines.Length && totalMatches < scanLimit; i++)
            {
                var excerpts = Excerpts(lines[i], regex);
                if (excerpts.Count == 0) continue;

                foreach (var excerpt in excerpts)
                {
                    if (totalMatches < maxResults) sb.AppendLine($"{file}:L{i + 1}  {excerpt}");
                    full?.AppendLine($"{file}:L{i + 1}  {excerpt}");
                }
                totalMatches++;
            }
        }

        if (totalMatches == 0)
        {
            var noMatchNote = skippedFiles > 0 ? $" ({skippedFiles} unreadable file(s) skipped)" : string.Empty;
            return PluginResult.Info($"No definition found for '{symbol}' under {resolved}{noMatchNote}.{ScopeNote}");
        }

        var header = $"[RESULTS] {Math.Min(totalMatches, maxResults)} definition(s) found for '{symbol}'";
        header += ToolOutputSpill.LimitNote("search_symbol", $"symbol={symbol} directory={directory}",
            totalMatches, maxResults, scanLimit, () => $"[RESULTS] {totalMatches} definition(s) of '{symbol}' under {resolved}:\n\n" + full!.ToString().TrimEnd());
        if (skippedFiles > 0)
            header += $" ({skippedFiles} unreadable file(s) skipped)";

        return header + ":\n\n" + sb.ToString().TrimEnd();
    }
}
