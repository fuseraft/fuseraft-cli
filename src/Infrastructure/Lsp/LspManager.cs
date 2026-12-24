namespace fuseraft.Infrastructure.Lsp;

/// <summary>
/// The configured language servers for one workspace, each started the first time a tool needs it and stopped with the
/// session. A server that exits is started again on the next call.
/// </summary>
public sealed class LspManager(string root, IReadOnlyDictionary<string, List<string>> servers) : IAsyncDisposable
{
    /// <summary>Languages fuseraft knows the file extensions of; another language is configured by its extension (".kiwi").</summary>
    internal static readonly IReadOnlyDictionary<string, string[]> Extensions = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["csharp"] = [".cs", ".csx"],
        ["fsharp"] = [".fs", ".fsi", ".fsx"],
        ["vb"] = [".vb"],
        ["typescript"] = [".ts", ".tsx", ".mts", ".cts"],
        ["javascript"] = [".js", ".jsx", ".mjs", ".cjs"],
        ["python"] = [".py", ".pyi"],
        ["go"] = [".go"],
        ["rust"] = [".rs"],
        ["c"] = [".c", ".h"],
        ["cpp"] = [".cpp", ".cc", ".cxx", ".hpp", ".hh", ".hxx", ".h"],
        ["java"] = [".java"],
        ["kotlin"] = [".kt", ".kts"],
        ["ruby"] = [".rb"],
        ["php"] = [".php"],
        ["lua"] = [".lua"],
        ["swift"] = [".swift"],
        ["zig"] = [".zig"],
        ["dart"] = [".dart"],
        ["elixir"] = [".ex", ".exs"],
        ["haskell"] = [".hs"],
        ["scala"] = [".scala"],
        ["shellscript"] = [".sh", ".bash"],
        ["html"] = [".html", ".htm"],
        ["css"] = [".css", ".scss", ".less"],
        ["json"] = [".json"],
        ["yaml"] = [".yaml", ".yml"],
    };

    /// <summary>Starts a server: the command, the workspace root. Tests swap in a fake.</summary>
    internal Func<IReadOnlyList<string>, string, CancellationToken, Task<LspClient>> Starter { get; init; } = LspClient.StartAsync;

    readonly Dictionary<string, LspClient> _clients = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _lock = new(1, 1);

    public string Root { get; } = root;

    /// <summary>The configured key for <paramref name="path"/>'s extension and the languageId to open it as; null when no server covers it.</summary>
    internal (string Key, IReadOnlyList<string> Command, string LanguageId)? ServerFor(string path)
    {
        var ext = Path.GetExtension(path);
        if (ext.Length == 0) return null;
        foreach (var (key, command) in servers)
        {
            if (command is not { Count: > 0 }) continue;
            foreach (var language in key.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (language.StartsWith('.') ? language.Equals(ext, StringComparison.OrdinalIgnoreCase)
                    : Extensions.TryGetValue(language, out var exts) && exts.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    return (key, command, LanguageId(language, ext));
            }
        }
        return null;
    }

    static string LanguageId(string language, string ext) => ext.ToLowerInvariant() switch
    {
        ".tsx" => "typescriptreact",
        ".jsx" => "javascriptreact",
        ".ts" or ".mts" or ".cts" => "typescript",
        ".js" or ".mjs" or ".cjs" => "javascript",
        _ => language.StartsWith('.') ? language[1..].ToLowerInvariant() : language.ToLowerInvariant(),
    };

    internal async Task<LspClient> ClientAsync(string key, IReadOnlyList<string> command, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_clients.TryGetValue(key, out var client) && !client.Exited) return client;
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
            client = await Starter(command, Root, ct).ConfigureAwait(false);
            _clients[key] = client;
            return client;
        }
        finally { _lock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients.Values)
            await client.DisposeAsync().ConfigureAwait(false);
        _clients.Clear();
    }
}
