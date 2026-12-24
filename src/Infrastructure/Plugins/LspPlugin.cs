using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using fuseraft.Core;
using fuseraft.Infrastructure.Lsp;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Code intelligence from the configured language servers: where a symbol is defined, where it's used, its type and
/// docs, and a file's errors and warnings. Read-only. Paths go through the FileSystem sandbox and deny rules, and
/// lines are shown only from files those would let <c>read_file</c> read.
/// </summary>
public sealed class LspPlugin(LspManager manager, IReadOnlyList<string>? denyPatterns = null, Func<IReadOnlyList<string>>? includedRoots = null)
{
    const int MaxLocations = 50;
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

    readonly Microsoft.Extensions.FileSystemGlobbing.Matcher? _denyMatcher = FileSystemSandbox.BuildDenyMatcher(denyPatterns);
    IReadOnlyList<string> _roots => includedRoots?.Invoke() ?? [];

    [Description("Go to definition: where the symbol at a place in a file is defined, as path:line:column with that line. " +
                 "More precise than searching for the name: it follows imports, overloads and types.")]
    public Task<string> Definition(
        [Description("File the symbol is used in.")] string path,
        [Description("1-based line the symbol is on.")] int line,
        [Description("The symbol's name as written on that line (its first occurrence there is used).")] string symbol,
        CancellationToken cancellationToken = default) =>
        Locations("textDocument/definition", path, line, symbol, new JsonObject(), cancellationToken);

    [Description("Find references: every place the symbol at a place in a file is used across the workspace, as path:line:column " +
                 "with each line, including its declaration.")]
    public Task<string> References(
        [Description("File the symbol is in.")] string path,
        [Description("1-based line the symbol is on.")] int line,
        [Description("The symbol's name as written on that line.")] string symbol,
        CancellationToken cancellationToken = default) =>
        Locations("textDocument/references", path, line, symbol,
            new JsonObject { ["context"] = new JsonObject { ["includeDeclaration"] = true } }, cancellationToken);

    [Description("Hover: the type, signature and documentation the language server gives for the symbol at a place in a file.")]
    public async Task<string> Hover(
        [Description("File the symbol is in.")] string path,
        [Description("1-based line the symbol is on.")] int line,
        [Description("The symbol's name as written on that line.")] string symbol,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (client, uri, position) = await PrepareAsync(path, line, symbol, cancellationToken).ConfigureAwait(false);
            var result = await client.RequestAsync("textDocument/hover", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri },
                ["position"] = position,
            }, RequestTimeout, cancellationToken).ConfigureAwait(false);
            var text = HoverText(result?["contents"]).Trim();
            return text.Length == 0 ? $"No hover information for '{symbol}' at {Rel(path)}:{line}." : Cap(text, 6000);
        }
        catch (LspToolException ex) { return PluginResult.Error(ex.Message); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException) { return PluginResult.Error($"Language server: {ex.Message}"); }
    }

    [Description("Diagnostics: the errors and warnings the language server reports for a file as it is on disk now. Run it after " +
                 "editing a file to see compile and type errors without a full build.")]
    public async Task<string> Diagnostics(
        [Description("File to check.")] string path,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (resolved, server) = Resolve(path);
            var client = await manager.ClientAsync(server.Key, server.Command, cancellationToken).ConfigureAwait(false);
            var uri = await client.SyncAsync(resolved, server.LanguageId).ConfigureAwait(false);
            var items = await client.DiagnosticsAsync(uri, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
            if (items.Count == 0) return $"No problems reported in {Rel(resolved)}.";
            var lines = items.OfType<JsonObject>()
                .Select(d => (Severity: d["severity"]?.GetValue<int>() ?? 1, Line: (d["range"]?["start"]?["line"]?.GetValue<int>() ?? 0) + 1,
                              Column: (d["range"]?["start"]?["character"]?.GetValue<int>() ?? 0) + 1, d))
                .OrderBy(x => x.Severity).ThenBy(x => x.Line)
                .Select(x => $"{Rel(resolved)}:{x.Line}:{x.Column} {SeverityName(x.Severity)}: {x.d["message"]?.GetValue<string>()?.ReplaceLineEndings(" ")}" +
                             Source(x.d))
                .ToList();
            var counts = items.OfType<JsonObject>().GroupBy(d => SeverityName(d["severity"]?.GetValue<int>() ?? 1)).Select(g => $"{g.Count()} {g.Key}{(g.Count() == 1 ? "" : "s")}");
            return $"{string.Join(", ", counts)}:\n" + string.Join('\n', lines.Take(100)) + (lines.Count > 100 ? $"\n… {lines.Count - 100} more" : "");
        }
        catch (LspToolException ex) { return PluginResult.Error(ex.Message); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException) { return PluginResult.Error($"Language server: {ex.Message}"); }
    }

    static string Source(JsonObject d)
    {
        var source = d["source"]?.ToString();
        var code = d["code"]?.ToString();
        return (source, code) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $" ({source} {code})",
            ({ Length: > 0 }, _) => $" ({source})",
            (_, { Length: > 0 }) => $" ({code})",
            _ => "",
        };
    }

    static string SeverityName(int severity) => severity switch { 1 => "error", 2 => "warning", 3 => "info", _ => "hint" };

    async Task<string> Locations(string method, string path, int line, string symbol, JsonObject extra, CancellationToken ct)
    {
        try
        {
            var (client, uri, position) = await PrepareAsync(path, line, symbol, ct).ConfigureAwait(false);
            extra["textDocument"] = new JsonObject { ["uri"] = uri };
            extra["position"] = position;
            var result = await client.RequestAsync(method, extra, RequestTimeout, ct).ConfigureAwait(false);
            var locations = ParseLocations(result).Distinct().ToList();
            if (locations.Count == 0)
                return method.EndsWith("definition") ? $"No definition found for '{symbol}' at {Rel(path)}:{line}." : $"No references found for '{symbol}' at {Rel(path)}:{line}.";
            var output = new StringBuilder();
            if (locations.Count > 1) output.AppendLine($"{locations.Count} locations:");
            foreach (var (file, l, c) in locations.Take(MaxLocations))
                output.AppendLine($"{Rel(file)}:{l + 1}:{c + 1}{LineText(file, l)}");
            if (locations.Count > MaxLocations) output.AppendLine($"… {locations.Count - MaxLocations} more");
            return output.ToString().TrimEnd();
        }
        catch (LspToolException ex) { return PluginResult.Error(ex.Message); }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException) { return PluginResult.Error($"Language server: {ex.Message}"); }
    }

    static IEnumerable<(string File, int Line, int Column)> ParseLocations(JsonNode? result)
    {
        var items = result switch { JsonArray a => a.OfType<JsonObject>(), JsonObject o => [o], _ => [] };
        foreach (var item in items)
        {
            var uri = (item["targetUri"] ?? item["uri"])?.GetValue<string>();
            var start = (item["targetSelectionRange"] ?? item["range"] ?? item["targetRange"])?["start"];
            if (uri is null || start is null) continue;
            yield return (LspClient.UriToPath(uri), start["line"]?.GetValue<int>() ?? 0, start["character"]?.GetValue<int>() ?? 0);
        }
    }

    async Task<(LspClient Client, string Uri, JsonObject Position)> PrepareAsync(string path, int line, string symbol, CancellationToken ct)
    {
        var (resolved, server) = Resolve(path);
        var lines = await File.ReadAllLinesAsync(resolved, ct).ConfigureAwait(false);
        if (line < 1 || line > lines.Length)
            throw new LspToolException($"{Rel(resolved)} has {lines.Length} lines; line {line} isn't one of them.");
        var column = Column(lines[line - 1], symbol)
            ?? throw new LspToolException($"'{symbol}' isn't on line {line} of {Rel(resolved)}: {Cap(lines[line - 1].Trim(), 200)}");
        var client = await manager.ClientAsync(server.Key, server.Command, ct).ConfigureAwait(false);
        var uri = await client.SyncAsync(resolved, server.LanguageId).ConfigureAwait(false);
        await client.WaitUntilReadyAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        return (client, uri, new JsonObject { ["line"] = line - 1, ["character"] = column });
    }

    /// <summary>Where <paramref name="symbol"/> starts on the line: its first whole-word occurrence, else its first occurrence.</summary>
    internal static int? Column(string text, string symbol)
    {
        symbol = symbol.Trim();
        if (symbol.Length == 0) return null;
        var word = Regex.Match(text, $@"(?<![\w$]){Regex.Escape(symbol)}(?![\w$])");
        if (word.Success) return word.Index;
        var any = text.IndexOf(symbol, StringComparison.Ordinal);
        return any < 0 ? null : any;
    }

    (string Path, (string Key, IReadOnlyList<string> Command, string LanguageId) Server) Resolve(string path)
    {
        var denial = FileSystemSandbox.ResolveSafe(path, manager.Root, [], _roots, out var resolved, _denyMatcher);
        if (denial is not null) throw new LspToolException(denial);
        if (!File.Exists(resolved)) throw new LspToolException($"File not found: {resolved}");
        var server = manager.ServerFor(resolved)
            ?? throw new LspToolException($"No language server is set up for {Path.GetExtension(resolved)} files. Add one under lsp.servers in ~/.fuseraft/settings.json, or use grep_file.");
        return (resolved, server);
    }

    // The line's text, when read_file could read the file: not outside the workspace, not deny-ruled.
    string LineText(string file, int line)
    {
        if (FileSystemSandbox.ResolveSafe(file, manager.Root, [], _roots, out var resolved, _denyMatcher) is not null) return "";
        try
        {
            var text = File.ReadLines(resolved).Skip(line).FirstOrDefault();
            return text is null ? "" : "  " + Cap(text.Trim(), 200);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    string Rel(string path)
    {
        var full = Path.GetFullPath(path);
        var rel = Path.GetRelativePath(manager.Root, full);
        return rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel) ? full : rel;
    }

    static string HoverText(JsonNode? contents) => contents switch
    {
        JsonObject o when o["value"] is { } v => o["language"] is { } lang ? $"```{lang}\n{v}\n```" : v.ToString(),
        JsonValue v => v.ToString(),
        JsonArray a => string.Join("\n\n", a.Select(HoverText).Where(s => s.Length > 0)),
        _ => "",
    };

    static string Cap(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    sealed class LspToolException(string message) : Exception(message);
}
