using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>
/// What <c>fuseraft govern</c> is told to enforce: the security settings, and where to report. Written by a run for each
/// Claude Code session it starts; without one, the hook enforces the defaults with the project as the sandbox.
/// </summary>
public sealed record GovernPolicy
{
    public SecurityConfig Security { get; init; } = new();

    /// <summary>The agent's name in the run, for the audit entries.</summary>
    public string? Agent { get; init; }

    /// <summary>Where the hook appends each refusal as a JSON line, for the run to fold into its own audit chain.</summary>
    public string? DecisionsPath { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
}

/// <summary>One call the hook refused.</summary>
public sealed record GovernDecision(string Tool, string? Target, string Reason, DateTimeOffset At);

/// <summary>
/// The decision behind <c>fuseraft govern</c>, a Claude Code PreToolUse hook: each tool call Claude Code is about to make
/// is checked against fuseraft's policy (the sandbox, the deny rules that protect secrets, the shell policy), including
/// the reads and commands Claude Code runs without asking for permission.
/// </summary>
public static class ClaudeCodeHook
{
    // Tool inputs that name a file or folder.
    private static readonly string[] PathKeys = ["file_path", "notebook_path", "path"];

    /// <summary>The refusal for this hook input, or null when fuseraft has no objection; also the tool and what it touches.</summary>
    public static (string? Denial, string Tool, string? Target) Decide(JsonObject input, PluginRegistry plugins)
    {
        var tool  = input["tool_name"]?.GetValue<string>() ?? "";
        var args  = input["tool_input"] as JsonObject ?? [];
        var cwd   = input["cwd"]?.GetValue<string>() is { Length: > 0 } c ? c : Directory.GetCurrentDirectory();
        var files = plugins.TryGet("FileSystem", out var f) ? f as FileSystemPlugin : null;
        var shell = plugins.TryGet("Shell", out var s) ? s as ShellPlugin : null;

        if (args["command"]?.GetValue<string>() is { Length: > 0 } command && tool.Equals("Bash", StringComparison.OrdinalIgnoreCase))
            return (shell?.PolicyDenial(command) ?? NamedSecret(command, cwd, files), tool, command);

        foreach (var key in PathKeys)
            if (args[key] is JsonValue v && v.TryGetValue<string>(out var raw) && raw.Length > 0)
            {
                var full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(cwd, raw));
                return (files?.PathDenial(full), tool, full);
            }
        return (null, tool, null);
    }

    // A command that names a file under a deny rule (`cat .env`) would read around the rule that blocks Read, and the hook
    // can't mask what the command prints, so it's refused. Only deny rules count: commands name paths outside the sandbox.
    private static string? NamedSecret(string command, string cwd, FileSystemPlugin? files)
    {
        if (files is null) return null;
        foreach (var word in command.Split([' ', '\t', '\n', ';', '|', '&', '<', '>', '(', ')', '`', '='], StringSplitOptions.RemoveEmptyEntries))
        {
            var token = word.Trim('"', '\'');
            if (token.Length == 0 || token.StartsWith('-') || token.Contains('$')) continue;
            if (token.StartsWith("~/", StringComparison.Ordinal))
                token = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), token[2..]);
            string full;
            try { full = Path.GetFullPath(Path.IsPathRooted(token) ? token : Path.Combine(cwd, token)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (files.DenyRuleDenial(full) is { } denial) return denial;
        }
        return null;
    }

    /// <summary>The hook's answer on stdout: a deny with its reason, which Claude Code shows the model; nothing otherwise.</summary>
    public static string? Output(string? denial) => denial is null ? null : new JsonObject
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"]            = "PreToolUse",
            ["permissionDecision"]       = "deny",
            ["permissionDecisionReason"] = $"fuseraft policy: {denial}",
        },
    }.ToJsonString();

    /// <summary>A registry configured with <paramref name="policy"/>'s security, so its plugins answer as they would in a run.</summary>
    public static PluginRegistry Plugins(GovernPolicy policy, string cwd)
    {
        var security = policy.Security.FileSystemSandboxPath is { Length: > 0 }
            ? policy.Security
            : policy.Security with { FileSystemSandboxPath = cwd };
        return new PluginRegistry().RegisterDefaults().Configure(security);
    }

    /// <summary>The hook command fuseraft puts in a Claude Code session's settings: this fuseraft, run with <paramref name="policyPath"/>.</summary>
    public static string Command(string policyPath)
    {
        var self = Environment.ProcessPath ?? "fuseraft";
        // Run as `dotnet fuseraft.dll`, the program is the host and the assembly is the app.
        var prefix = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? $"{Quote(self)} {Quote(typeof(ClaudeCodeHook).Assembly.Location)}"
            : Quote(self);
        // A single-file fuseraft unpacks itself under HOME on every start, and in an OS sandbox HOME is read-only: name a
        // folder the sandbox keeps writable, or the hook dies before it decides and Claude Code runs the call unchecked.
        var unpack = OperatingSystem.IsWindows() ? "" : $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={Quote(UnpackFolder)} ";
        return $"{unpack}{prefix} govern --policy {Quote(policyPath)}";
    }

    /// <summary>Where a single-file fuseraft run as the hook unpacks itself: under the temp folder the OS sandbox keeps writable.</summary>
    public static string UnpackFolder => Path.Combine(Core.FuseraftPaths.SystemTempRoot, "bundle");

    /// <summary>The settings fragment that runs the hook before every tool call.</summary>
    public static JsonObject HookSettings(string policyPath) => new()
    {
        ["hooks"] = new JsonObject
        {
            ["PreToolUse"] = new JsonArray(new JsonObject
            {
                ["matcher"] = "*",
                ["hooks"] = new JsonArray(new JsonObject { ["type"] = "command", ["command"] = Command(policyPath), ["timeout"] = 30 }),
            }),
        },
    };

    /// <summary>
    /// <paramref name="meta"/> (the configured session/new <c>_meta</c>) with the hook added to <c>claudeCode.options.settings.hooks</c>,
    /// keeping any hooks already there. Null when the settings are given as a file, which fuseraft can't add to.
    /// </summary>
    public static JsonObject? WithHook(JsonObject? meta, string policyPath)
    {
        var result   = meta?.DeepClone() as JsonObject ?? [];
        var claude   = Child(result, "claudeCode");
        var options  = Child(claude, "options");
        if (options["settings"] is JsonValue) return null;
        var settings = Child(options, "settings");
        var hooks    = Child(settings, "hooks");
        if (hooks["PreToolUse"] is not JsonArray pre) hooks["PreToolUse"] = pre = [];
        pre.Add(HookSettings(policyPath)["hooks"]!["PreToolUse"]![0]!.DeepClone());
        return result;
    }

    private static JsonObject Child(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing) return existing;
        var made = new JsonObject();
        parent[key] = made;
        return made;
    }

    private static string Quote(string s) =>
        OperatingSystem.IsWindows() ? $"\"{s}\"" : "'" + s.Replace("'", "'\\''") + "'";
}

/// <summary>
/// Appends to a hash-chain audit file in the format <c>fuseraft log audit --verify</c> checks, from a process that lives
/// for one entry (a hook): each append reads the chain's tip under a lock and links to it.
/// </summary>
public static class AuditChainFile
{
    public static void Append(string path, string agentId, string action, string decision, DateTimeOffset? at = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var (seq, previous) = Tip(stream);
                var timestamp = at ?? DateTimeOffset.UtcNow;
                var entry = new JsonObject
                {
                    ["seq"]           = seq,
                    ["timestamp"]     = timestamp,
                    ["agent_id"]      = agentId,
                    ["action"]        = action,
                    ["decision"]      = decision,
                    ["previous_hash"] = previous,
                    ["hash"]          = Hash(seq, timestamp, agentId, action, decision, previous),
                };
                stream.Seek(0, SeekOrigin.End);
                var bytes = Encoding.UTF8.GetBytes(entry.ToJsonString() + "\n");
                stream.Write(bytes);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>The same hash <c>fuseraft log audit --verify</c> recomputes.</summary>
    public static string Hash(long seq, DateTimeOffset timestamp, string agentId, string action, string decision, string previousHash) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{seq}|{timestamp:O}|{agentId}|{action}|{decision}|{previousHash}"))).ToLowerInvariant();

    private static (long Seq, string Previous) Tip(FileStream stream)
    {
        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        string? last = null;
        long count = 0;
        while (reader.ReadLine() is { } line)
            if (line.Length > 0) { last = line; count++; }
        if (last is null) return (0, "");
        var node = JsonNode.Parse(last);
        return (count, node?["hash"]?.GetValue<string>() ?? "");
    }

    /// <summary>Where a Claude Code session governed outside a fuseraft run keeps its chain.</summary>
    public static string StandalonePath(string cwd, string? claudeSessionId)
    {
        var slug = FuseraftPaths.ProjectSlug(Path.GetFullPath(cwd));
        var id   = claudeSessionId is { Length: > 0 } s ? "claude-" + new string(s.Where(char.IsLetterOrDigit).Take(12).ToArray()) : "claude";
        return Path.Combine(FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalSessions, slug), id, "audit-chain.jsonl");
    }
}
