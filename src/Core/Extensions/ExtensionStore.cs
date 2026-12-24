using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using fuseraft.Core.Models.Config;

namespace fuseraft.Core.Extensions;

/// <summary>An extension's <c>fuseraft-extension.json</c>.</summary>
public sealed record ExtensionManifest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string? Version = null,
    [property: JsonPropertyName("description")] string? Description = null);

/// <summary>What fuseraft knows about one installed extension.</summary>
public sealed record ExtensionRecord
{
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("ref")] public string? Ref { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    /// <summary>The hash of the MCP servers and hooks you approved; they load only while it matches.</summary>
    [JsonPropertyName("approved")] public string? Approved { get; init; }
    [JsonPropertyName("installedAt")] public DateTime InstalledAt { get; init; } = DateTime.UtcNow;
}

/// <summary>An enabled extension, ready to contribute: its folder and record.</summary>
public sealed record InstalledExtension(string Name, string Directory, ExtensionRecord Record, ExtensionManifest? Manifest)
{
    /// <summary>Its MCP servers and hooks, unchanged since you approved them.</summary>
    public bool RunnablesApproved => Record.Approved is { } approved && approved == ExtensionStore.RunnablesHash(Directory);
}

/// <summary>
/// Extensions: bundles of skills, subagents, commands, output styles, MCP servers and hooks, installed from a git URL or
/// a folder into <c>~/.fuseraft/extensions/&lt;name&gt;</c>. Programs (MCP servers, hooks) run only after you approve them.
/// </summary>
public static partial class ExtensionStore
{
    public const string ManifestFile = "fuseraft-extension.json";
    public const string McpFile = "mcp.json";
    public const string HooksFile = "hooks.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
    };

    public static string Root => Path.Combine(FuseraftPaths.GlobalRoot, "extensions");
    private static string StatePath => Path.Combine(Root, "state.json");

    public static string? NameProblem(string name) =>
        NamePattern().IsMatch(name) ? null : $"'{name}' isn't a valid extension name (lowercase letters, digits, - and _, up to 64).";

    public static Dictionary<string, ExtensionRecord> LoadState()
    {
        try
        {
            return File.Exists(StatePath)
                ? new(JsonSerializer.Deserialize<Dictionary<string, ExtensionRecord>>(File.ReadAllText(StatePath), Json) ?? [], StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (JsonException) { return new(StringComparer.Ordinal); }
    }

    public static void SaveState(Dictionary<string, ExtensionRecord> state)
    {
        Directory.CreateDirectory(Root);
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, StatePath, overwrite: true);
    }

    /// <summary>Reads a folder's manifest; null with <paramref name="error"/> when it's missing or wrong.</summary>
    public static ExtensionManifest? ReadManifest(string dir, out string? error)
    {
        error = null;
        var path = Path.Combine(dir, ManifestFile);
        if (!File.Exists(path)) { error = $"no {ManifestFile} at its top level"; return null; }
        try
        {
            var manifest = JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(path), Json);
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.Name)) { error = $"{ManifestFile} has no \"name\""; return null; }
            error = NameProblem(manifest.Name);
            return error is null ? manifest : null;
        }
        catch (JsonException ex) { error = $"{ManifestFile} isn't valid JSON ({ex.Message})"; return null; }
    }

    /// <summary>Every installed extension, enabled or not.</summary>
    public static List<InstalledExtension> All() =>
        [.. LoadState().OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new InstalledExtension(kv.Key, Path.Combine(Root, kv.Key), kv.Value, ReadManifest(Path.Combine(Root, kv.Key), out _)))];

    /// <summary>The enabled extensions whose folders are there.</summary>
    public static List<InstalledExtension> Enabled() =>
        [.. All().Where(e => e.Record.Enabled && System.IO.Directory.Exists(e.Directory))];

    private static IEnumerable<(string Directory, string Scope)> Folders(string sub) =>
        Enabled().Select(e => (Path.Combine(e.Directory, sub), $"extension:{e.Name}")).Where(d => System.IO.Directory.Exists(d.Item1));

    public static IEnumerable<string> SkillDirs() => Folders("skills").Select(d => d.Directory);
    public static IEnumerable<(string Directory, string Scope)> AgentDirs() => Folders("agents");
    public static IEnumerable<(string Directory, string Scope)> CommandDirs() => Folders("commands");
    public static IEnumerable<string> StyleDirs() => Folders("styles").Select(d => d.Directory);

    /// <summary>A hash of what would run: the extension's <c>mcp.json</c> and <c>hooks.json</c>. Empty when it has neither.</summary>
    public static string RunnablesHash(string dir)
    {
        var parts = new[] { McpFile, HooksFile }.Select(f => Path.Combine(dir, f)).Where(File.Exists).Select(f => Path.GetFileName(f) + "\n" + File.ReadAllText(f)).ToList();
        return parts.Count == 0 ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n\0", parts))));
    }

    private sealed record McpFileShape([property: JsonPropertyName("mcpServers")] List<McpServerConfig>? McpServers);

    /// <summary>The MCP servers an extension declares; <paramref name="error"/> says why it couldn't read them.</summary>
    public static List<McpServerConfig> McpServers(string dir, out string? error)
    {
        error = null;
        var path = Path.Combine(dir, McpFile);
        if (!File.Exists(path)) return [];
        try { return JsonSerializer.Deserialize<McpFileShape>(File.ReadAllText(path), Json)?.McpServers ?? []; }
        catch (JsonException ex) { error = $"{McpFile}: {ex.Message}"; return []; }
    }

    /// <summary>The hooks an extension declares, in the shape of settings.json's <c>hooks</c>.</summary>
    public static HooksConfig? Hooks(string dir, out string? error)
    {
        error = null;
        var path = Path.Combine(dir, HooksFile);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<HooksConfig>(File.ReadAllText(path), Json); }
        catch (JsonException ex) { error = $"{HooksFile}: {ex.Message}"; return null; }
    }

    /// <summary>Exactly what approving would let run, one line each.</summary>
    public static List<string> DescribeRunnables(string dir)
    {
        var lines = McpServers(dir, out _).Select(s => $"MCP server {s.Name}: " + (s.Url ?? string.Join(' ', new[] { s.Command ?? "" }.Concat(s.Args)))).ToList();
        if (Hooks(dir, out _) is { } hooks)
            foreach (var (evt, list) in HookLists(hooks))
                lines.AddRange(list.Select(h => $"hook {evt}: {string.Join(' ', h.Command)}"));
        return lines;
    }

    public static IEnumerable<(string Event, List<HookCommand> List)> HookLists(HooksConfig hooks) =>
        new (string, List<HookCommand>?)[]
        {
            ("preToolUse", hooks.PreToolUse), ("postToolUse", hooks.PostToolUse), ("turnEnd", hooks.TurnEnd),
            ("approvalRequested", hooks.ApprovalRequested), ("userPromptSubmit", hooks.UserPromptSubmit),
            ("sessionStart", hooks.SessionStart), ("sessionEnd", hooks.SessionEnd), ("preCompact", hooks.PreCompact),
            ("subagentStop", hooks.SubagentStop),
        }.Where(p => p.Item2 is { Count: > 0 }).Select(p => (p.Item1, p.Item2!));

    /// <summary>Your hooks with each approved extension's added after them.</summary>
    public static HooksConfig? MergeHooks(HooksConfig? own, IEnumerable<HooksConfig> extra)
    {
        var all = extra.ToList();
        if (all.Count == 0) return own;
        List<HookCommand>? Join(Func<HooksConfig, List<HookCommand>?> pick)
        {
            var joined = (own is null ? [] : pick(own) ?? []).Concat(all.SelectMany(h => pick(h) ?? [])).ToList();
            return joined.Count == 0 ? null : joined;
        }
        return (own ?? new HooksConfig()) with
        {
            PreToolUse = Join(h => h.PreToolUse), PostToolUse = Join(h => h.PostToolUse), TurnEnd = Join(h => h.TurnEnd),
            ApprovalRequested = Join(h => h.ApprovalRequested), UserPromptSubmit = Join(h => h.UserPromptSubmit),
            SessionStart = Join(h => h.SessionStart), SessionEnd = Join(h => h.SessionEnd), PreCompact = Join(h => h.PreCompact),
            SubagentStop = Join(h => h.SubagentStop),
        };
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex NamePattern();
}
