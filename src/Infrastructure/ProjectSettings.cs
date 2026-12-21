using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using fuseraft.Core;
using fuseraft.Core.Models.Config;

namespace fuseraft.Infrastructure;

/// <summary>
/// A project's <c>.fuseraft/settings.json</c>, keyed like the global config. Settings that cost money or send data
/// somewhere (<c>provider.headers</c>, <c>provider.modelId</c>) are used only once you approve the file; settings that
/// only restrict (<c>repl.safeMode</c>, <c>repl.sandbox</c>, <c>repl.disabledTools</c>) always apply. Anything else in
/// the file is reported and ignored: your keys, endpoint and look never come from a project.
/// </summary>
public sealed partial record ProjectSettings
{
    /// <summary>The project file, relative to the directory fuseraft runs in.</summary>
    public static readonly string FileName = Path.Combine(".fuseraft", "settings.json");

    /// <summary>
    /// True when <paramref name="projectDirectory"/>'s file is the global <c>settings.json</c>, as it is in the home
    /// directory: that file is yours, so it is never read or written as a project's.
    /// </summary>
    public static bool IsGlobalFile(string projectDirectory)
    {
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(Path.Combine(projectDirectory, FileName)), Path.GetFullPath(FuseraftPaths.GlobalConfig), cmp);
    }

    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string? ModelId { get; init; }
    public bool SafeMode { get; init; }
    /// <summary><c>container</c>, or null: a project can ask for the stricter sandbox, never a looser one.</summary>
    public string? Sandbox { get; init; }
    public List<string> DisabledTools { get; init; } = [];
    /// <summary>Globs the FileSystem, Search and Git tools may never touch, on top of the built-in ones.</summary>
    public List<string> FileSystemDeny { get; init; } = [];
    /// <summary>Text a shell command may not contain, on top of the built-in patterns.</summary>
    public List<string> ShellDeny { get; init; } = [];
    /// <summary>False lets chats here read credential files (SSH keys, <c>.netrc</c>, ...); it waits for approval.</summary>
    public bool DenyCredentialFiles { get; init; } = true;
    /// <summary>A lower cap on the uncached input tokens one turn may spend; it only ever lowers yours.</summary>
    public int? MaxTurnInputTokens { get; init; }
    /// <summary>The approval policy for chats here: <c>off</c> always applies, anything else waits for approval.</summary>
    public string? ApprovalPolicy { get; init; }
    /// <summary>Optional plugins chats here start with on; they wait for approval.</summary>
    public List<string> Plugins { get; init; } = [];
    /// <summary>The model for <c>/explore</c>, <c>/locate</c> and <c>/delegate</c>; it waits for approval.</summary>
    public string? SubagentModel { get; init; }
    /// <summary>The model for saving memories and titling chats; it waits for approval.</summary>
    public string? MemoryModel { get; init; }
    /// <summary>MCP servers chats here connect to, after yours; they wait for approval.</summary>
    public List<McpServerConfig> McpServers { get; init; } = [];

    private static readonly JsonSerializerOptions McpRead = new()
    {
        PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly JsonSerializerOptions McpWrite = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    internal static readonly JsonSerializerOptions McpCanonical = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private bool PolicyLoosens => ApprovalPolicy is not null && !IsOff(ApprovalPolicy);

    internal static bool IsOff(string policy) => policy.Trim().Equals("off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the file sets anything that waits for your approval.</summary>
    public bool NeedsApproval => Headers.Count > 0 || ModelId is not null || !DenyCredentialFiles
                                 || PolicyLoosens || Plugins.Count > 0 || SubagentModel is not null || MemoryModel is not null
                                 || McpServers.Count > 0;

    public bool IsEmpty => !NeedsApproval && !SafeMode && Sandbox is null && DisabledTools.Count == 0
                           && FileSystemDeny.Count == 0 && ShellDeny.Count == 0 && MaxTurnInputTokens is null && ApprovalPolicy is null;

    /// <summary>The keys the file may hold, for messages.</summary>
    public const string Keys = "provider.headers, provider.modelId, repl.safeMode, repl.sandbox, repl.disabledTools, " +
                              "repl.maxTurnInputTokens, repl.approvalPolicy, repl.plugins, subagent.model, memory.model, mcpServers, " +
                              "security.fileSystemDeny, security.shellDeny and security.denyCredentialFiles";

    /// <summary>The settings in <paramref name="projectDirectory"/>'s file, and what's wrong with it.</summary>
    public static (ProjectSettings Settings, List<string> Problems) Load(string projectDirectory)
    {
        var problems = new List<string>();
        var path     = Path.Combine(projectDirectory, FileName);
        if (!File.Exists(path) || IsGlobalFile(projectDirectory)) return (new(), problems);

        var headers  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? model = null, sandbox = null, policy = null, subagentModel = null, memoryModel = null;
        int? maxTurnInput = null;
        var plugins = new List<string>();
        var mcpServers = new List<McpServerConfig>();
        bool safeMode = false, denyCredentialFiles = true;
        var disabled = new List<string>();
        var fsDeny = new List<string>();
        var shellDeny = new List<string>();
        void Problem(string text) => problems.Add($"{FileName}: {text}");
        void NotASetting(string key) => Problem($"'{key}' isn't a project setting; it may hold {Keys}.");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (new(), [$"{FileName} must be a JSON object."]);
            foreach (var section in doc.RootElement.EnumerateObject())
            {
                if (section.Name == "mcpServers")
                {
                    if (section.Value.ValueKind != JsonValueKind.Array) Problem("mcpServers must be a list of servers.");
                    else foreach (var entry in section.Value.EnumerateArray()) ReadMcpServer(entry, mcpServers, Problem);
                    continue;
                }
                if (section.Name is not ("provider" or "repl" or "security" or "subagent" or "memory") || section.Value.ValueKind != JsonValueKind.Object)
                {
                    NotASetting(section.Name);
                    continue;
                }
                foreach (var field in section.Value.EnumerateObject())
                {
                    var key = $"{section.Name}.{field.Name}";
                    var v   = field.Value;
                    switch (key)
                    {
                        case "provider.headers" when v.ValueKind == JsonValueKind.Object:
                            foreach (var header in v.EnumerateObject())
                            {
                                if (header.Value.ValueKind != JsonValueKind.String)
                                    Problem($"the value of {header.Name} must be a string.");
                                else if (ModelHeaders.Check(header.Name, header.Value.GetString()!, allowVariables: false) is { } error)
                                    Problem(error);
                                else
                                    headers[header.Name] = header.Value.GetString()!;
                            }
                            break;
                        case "provider.modelId" or "subagent.model" or "memory.model":
                            if (v.ValueKind != JsonValueKind.String) Problem($"{key} must be a string.");
                            else if (CheckModel(v.GetString()!, key) is { } modelError) Problem(modelError);
                            else if (key == "provider.modelId") model = v.GetString()!.Trim();
                            else if (key == "subagent.model") subagentModel = v.GetString()!.Trim();
                            else memoryModel = v.GetString()!.Trim();
                            break;
                        case "repl.maxTurnInputTokens":
                            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var cap) && cap > 0) maxTurnInput = cap;
                            else Problem("repl.maxTurnInputTokens must be a positive whole number.");
                            break;
                        case "repl.approvalPolicy":
                            if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
                                Problem("repl.approvalPolicy must be smart, off, or a rule in words.");
                            else if (v.GetString()!.Length > 2000 || v.GetString()!.Any(c => char.IsControl(c) && c is not '\n'))
                                Problem("repl.approvalPolicy is longer than 2000 characters, or has a control character in it.");
                            else policy = v.GetString()!.Trim();
                            break;
                        case "repl.safeMode":
                            if (v.ValueKind == JsonValueKind.True) safeMode = true;
                            else Problem("repl.safeMode can only be true: a project can turn safe mode on, not off.");
                            break;
                        case "repl.sandbox":
                            if (v.ValueKind == JsonValueKind.String && v.GetString() == "container") sandbox = "container";
                            else Problem("repl.sandbox can only be \"container\": a project can ask for the stricter sandbox, not a looser one.");
                            break;
                        case "repl.disabledTools" or "repl.plugins" when v.ValueKind == JsonValueKind.Array:
                            foreach (var entry in v.EnumerateArray())
                            {
                                if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                                    (key == "repl.plugins" ? plugins : disabled).Add(entry.GetString()!.Trim());
                                else
                                    Problem($"{key} must be a list of {(key == "repl.plugins" ? "plugin" : "tool or category")} names.");
                            }
                            break;
                        case "security.fileSystemDeny" or "security.shellDeny" when v.ValueKind == JsonValueKind.Array:
                            foreach (var entry in v.EnumerateArray())
                            {
                                if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                                    (key == "security.shellDeny" ? shellDeny : fsDeny).Add(entry.GetString()!.Trim());
                                else
                                    Problem($"{key} must be a list of patterns.");
                            }
                            break;
                        case "security.denyCredentialFiles":
                            if (v.ValueKind == JsonValueKind.False) denyCredentialFiles = false;
                            else Problem("security.denyCredentialFiles can only be false, to let chats here read credential files; true is already the default.");
                            break;
                        case "provider.headers" or "repl.disabledTools" or "repl.plugins" or "security.fileSystemDeny" or "security.shellDeny":
                            Problem($"{key} has the wrong type.");
                            break;
                        default:
                            NotASetting(key);
                            break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"{FileName} couldn't be read: {ex.Message}");
        }
        return (new()
        {
            Headers = headers, ModelId = model, SafeMode = safeMode, Sandbox = sandbox,
            DisabledTools = [.. disabled.Distinct(StringComparer.OrdinalIgnoreCase)],
            FileSystemDeny = [.. fsDeny.Distinct()], ShellDeny = [.. shellDeny.Distinct(StringComparer.OrdinalIgnoreCase)],
            DenyCredentialFiles = denyCredentialFiles,
            MaxTurnInputTokens = maxTurnInput, ApprovalPolicy = policy,
            Plugins = [.. plugins.Distinct(StringComparer.OrdinalIgnoreCase)],
            SubagentModel = subagentModel, MemoryModel = memoryModel, McpServers = mcpServers,
        }, problems);
    }

    private static void ReadMcpServer(JsonElement entry, List<McpServerConfig> servers, Action<string> problem)
    {
        McpServerConfig? server;
        try { server = entry.Deserialize<McpServerConfig>(McpRead); }
        catch (JsonException ex)
        {
            problem($"an mcpServers entry isn't a server: {ex.Message}");
            return;
        }
        if (server is null) return;
        if (CheckMcpServer(server) is { } error) problem($"mcpServers: {error}");
        else if (servers.Any(s => s.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase)))
            problem($"mcpServers names {server.Name} twice.");
        else servers.Add(server);
    }

    /// <summary>Why <paramref name="server"/> can't be a project's MCP server, or null.</summary>
    public static string? CheckMcpServer(McpServerConfig server)
    {
        if (!McpNamePattern().IsMatch(server.Name))
            return $"'{server.Name}' isn't a server name: use letters, digits, '-', '_' and '.'.";
        var stdio = server.Transport.Equals("stdio", StringComparison.OrdinalIgnoreCase);
        if (!stdio && !server.Transport.Equals("http", StringComparison.OrdinalIgnoreCase))
            return $"{server.Name}: transport must be stdio or http.";
        if (stdio && string.IsNullOrWhiteSpace(server.Command)) return $"{server.Name}: a stdio server needs a command.";
        if (!stdio && (!Uri.TryCreate(server.Url, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http")))
            return $"{server.Name}: an http server needs an http or https url.";
        if (server.LimitProblem() is { } limitProblem) return limitProblem;
        if (server.OAuth?.ClientSecret is not null)
            return $"{server.Name}: oauth.clientSecret can't be in a project file, which is committed.";
        string?[] values = [server.Command, server.Url, server.WorkingDirectory, .. server.Args, .. server.Env.Values, .. server.Headers.Values];
        if (values.Any(v => v?.Contains("${") == true))
            return $"{server.Name} uses ${{...}}, which a project file can't: a server that needs a secret belongs in your own config (/mcp add).";
        if (values.Any(v => v?.Any(c => c is '\r' or '\n' or '\0') == true))
            return $"{server.Name} has a line break in a value.";
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex McpNamePattern();

    /// <summary>How a server starts or where it is, for showing before you approve it.</summary>
    public static string Describe(McpServerConfig server) =>
        server.Transport.Equals("http", StringComparison.OrdinalIgnoreCase)
            ? server.Url!
            : string.Join(' ', new[] { server.Command! }.Concat(server.Args.Select(a => a.Any(char.IsWhiteSpace) || a.Length == 0 ? $"\"{a}\"" : a)));

    /// <summary>Why <paramref name="model"/> can't be a project's <paramref name="key"/>, or null.</summary>
    public static string? CheckModel(string model, string key = "provider.modelId") =>
        string.IsNullOrWhiteSpace(model) ? $"{key} is empty."
        : model.Length > 200 ? $"{key} is longer than 200 characters."
        : model.Any(char.IsControl) ? $"{key} has a control character in it."
        : null;

    /// <summary>Writes these settings as <paramref name="projectDirectory"/>'s file, or deletes it when they're empty.</summary>
    public void Save(string projectDirectory)
    {
        if (IsGlobalFile(projectDirectory))
            throw new InvalidOperationException($"{FileName} here is the global settings file, not a project's.");
        var path = Path.Combine(projectDirectory, FileName);
        if (IsEmpty)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        var provider = new Dictionary<string, object>();
        if (ModelId is not null) provider["modelId"] = ModelId;
        if (Headers.Count > 0) provider["headers"] = Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase).ToDictionary();
        var repl = new Dictionary<string, object>();
        if (SafeMode) repl["safeMode"] = true;
        if (Sandbox is not null) repl["sandbox"] = Sandbox;
        if (DisabledTools.Count > 0) repl["disabledTools"] = DisabledTools;
        if (MaxTurnInputTokens is { } cap) repl["maxTurnInputTokens"] = cap;
        if (ApprovalPolicy is not null) repl["approvalPolicy"] = ApprovalPolicy;
        if (Plugins.Count > 0) repl["plugins"] = Plugins;
        var security = new Dictionary<string, object>();
        if (FileSystemDeny.Count > 0) security["fileSystemDeny"] = FileSystemDeny;
        if (ShellDeny.Count > 0) security["shellDeny"] = ShellDeny;
        if (!DenyCredentialFiles) security["denyCredentialFiles"] = false;
        var doc = new Dictionary<string, object>();
        if (provider.Count > 0) doc["provider"] = provider;
        if (repl.Count > 0) doc["repl"] = repl;
        if (security.Count > 0) doc["security"] = security;
        if (SubagentModel is not null) doc["subagent"] = new Dictionary<string, object> { ["model"] = SubagentModel };
        if (MemoryModel is not null) doc["memory"] = new Dictionary<string, object> { ["model"] = MemoryModel };
        if (McpServers.Count > 0) doc["mcpServers"] = JsonSerializer.SerializeToElement(McpServers, McpWrite);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
    }

    /// <summary>What <paramref name="projectDirectory"/>'s file means for a session now, approval included.</summary>
    public static ProjectSession Session(string projectDirectory)
    {
        var (settings, problems) = Load(projectDirectory);
        var approved = !settings.NeedsApproval || ProjectApprovals.IsApproved(settings);
        if (!approved) problems.Add(PendingWarning(settings, ProjectApprovals.WasApproved(projectDirectory)));
        return new(settings, approved, problems);
    }

    /// <summary>The settings that wait for approval, as <c>key = value</c> lines.</summary>
    public IEnumerable<string> ApprovalLines()
    {
        if (ModelId is not null) yield return $"provider.modelId = {ModelId}";
        foreach (var (name, value) in Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            yield return $"provider.headers.{name} = {value}";
        if (!DenyCredentialFiles) yield return "security.denyCredentialFiles = false";
        if (PolicyLoosens) yield return $"repl.approvalPolicy = {ApprovalPolicy}";
        if (Plugins.Count > 0) yield return $"repl.plugins = {string.Join(", ", Plugins)}";
        if (SubagentModel is not null) yield return $"subagent.model = {SubagentModel}";
        if (MemoryModel is not null) yield return $"memory.model = {MemoryModel}";
        foreach (var server in McpServers)
        {
            yield return $"mcpServers.{server.Name} = {Describe(server)}";
            if (server.WorkingDirectory is { } dir) yield return $"mcpServers.{server.Name}.workingDirectory = {dir}";
            foreach (var (key, value) in server.Env) yield return $"mcpServers.{server.Name}.env.{key} = {value}";
            foreach (var (key, value) in server.Headers) yield return $"mcpServers.{server.Name}.headers.{key} = {value}";
        }
    }

    /// <summary>The settings that always apply, as <c>key = value</c> lines.</summary>
    public IEnumerable<string> RestrictionLines()
    {
        if (SafeMode) yield return "repl.safeMode = true";
        if (Sandbox is not null) yield return $"repl.sandbox = {Sandbox}";
        if (DisabledTools.Count > 0) yield return $"repl.disabledTools = {string.Join(", ", DisabledTools)}";
        if (FileSystemDeny.Count > 0) yield return $"security.fileSystemDeny = {string.Join(", ", FileSystemDeny)}";
        if (ShellDeny.Count > 0) yield return $"security.shellDeny = {string.Join(", ", ShellDeny)}";
        if (MaxTurnInputTokens is { } cap) yield return $"repl.maxTurnInputTokens = {cap}";
        if (ApprovalPolicy is { } off && IsOff(off)) yield return "repl.approvalPolicy = off";
    }

    private static string PendingWarning(ProjectSettings settings, bool changed)
    {
        var keys  = settings.ApprovalLines().Select(l => l[..l.IndexOf(" = ", StringComparison.Ordinal)])
            .Where(k => !k.StartsWith("mcpServers.", StringComparison.Ordinal) || k.Count(c => c == '.') == 1).ToList();
        var names = keys.Count == 1 ? keys[0] : $"{string.Join(", ", keys[..^1])} and {keys[^1]}";
        var are = keys.Count == 1 ? "isn't" : "aren't";
        return changed
            ? $"{FileName} changed since you approved it, so its {names} {are} used until you approve it again: run fuseraft settings trust here."
            : $"{FileName} sets {names}, which {are} used until you approve the file: run fuseraft settings trust here.";
    }
}

/// <summary>A project's settings as a session uses them: the approved ones, the restrictions, and what to warn about.</summary>
public sealed record ProjectSession(ProjectSettings File, bool Approved, List<string> Warnings)
{
    public static readonly ProjectSession None = new(new ProjectSettings(), true, []);

    public IReadOnlyDictionary<string, string> Headers => Approved ? File.Headers : new Dictionary<string, string>();
    public string? ModelId => Approved ? File.ModelId : null;
    public bool SafeMode => File.SafeMode;
    public string? Sandbox => File.Sandbox;
    public IReadOnlyList<string> DisabledTools => File.DisabledTools;
    public IReadOnlyList<string> FileSystemDeny => File.FileSystemDeny;
    public IReadOnlyList<string> ShellDeny => File.ShellDeny;
    public bool DenyCredentialFiles => !Approved || File.DenyCredentialFiles;
    public int? MaxTurnInputTokens => File.MaxTurnInputTokens;
    /// <summary><c>off</c> whether approved or not, since it only means more prompts; any other policy once approved.</summary>
    public string? ApprovalPolicy => File.ApprovalPolicy is { } p && (ProjectSettings.IsOff(p) || Approved) ? p : null;
    public IReadOnlyList<string> Plugins => Approved ? File.Plugins : [];
    public string? SubagentModel => Approved ? File.SubagentModel : null;
    public string? MemoryModel => Approved ? File.MemoryModel : null;
    public IReadOnlyList<McpServerConfig> McpServers => Approved ? File.McpServers : [];

    /// <summary>The file's settings when some wait for approval, for a caller that can ask.</summary>
    public ProjectSettings? Pending => Approved ? null : File;
}

/// <summary>
/// The project settings files you approved, in <c>~/.fuseraft/trusted-settings.json</c>, by what they set: a file is used
/// when the settings that need approval are exactly ones you approved, wherever it is (another clone, a bot's worktree),
/// and stops being used when they change, until you approve it again. The same rule as enabling a bot.
/// </summary>
public static class ProjectApprovals
{
    private sealed record Approval(string Path, string Fingerprint, DateTimeOffset At);

    public static string FilePath => Path.Combine(FuseraftPaths.GlobalRoot, "trusted-settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>
    /// A short hash of the settings that need approval: header names case-insensitively, values as written. Restrictions
    /// aren't in it, so tightening a file you approved keeps it approved.
    /// </summary>
    public static string Fingerprint(ProjectSettings settings)
    {
        var text = string.Concat(settings.Headers.OrderBy(h => h.Key.ToLowerInvariant(), StringComparer.Ordinal)
            .Select(h => $"header\n{h.Key.ToLowerInvariant()}\n{h.Value}\n"));
        if (settings.ModelId is not null) text += $"modelId\n{settings.ModelId}\n";
        if (!settings.DenyCredentialFiles) text += "denyCredentialFiles\nfalse\n";
        if (settings.ApprovalPolicy is { } policy && !ProjectSettings.IsOff(policy)) text += $"approvalPolicy\n{policy}\n";
        foreach (var plugin in settings.Plugins.Select(p => p.ToLowerInvariant()).Order(StringComparer.Ordinal))
            text += $"plugin\n{plugin}\n";
        if (settings.SubagentModel is not null) text += $"subagentModel\n{settings.SubagentModel}\n";
        if (settings.MemoryModel is not null) text += $"memoryModel\n{settings.MemoryModel}\n";
        if (settings.McpServers.Count > 0)
            text += $"mcpServers\n{JsonSerializer.Serialize(settings.McpServers.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase), ProjectSettings.McpCanonical)}\n";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    public static bool IsApproved(ProjectSettings settings)
    {
        var fingerprint = Fingerprint(settings);
        return Load().Any(a => a.Fingerprint == fingerprint);
    }

    /// <summary>Whether some version of <paramref name="projectDirectory"/>'s file was approved there.</summary>
    public static bool WasApproved(string projectDirectory) => Load().Any(a => a.Path == Full(projectDirectory));

    /// <summary>Approves <paramref name="settings"/>, as <paramref name="projectDirectory"/>'s file sets them now, replacing its earlier approval.</summary>
    public static void Approve(string projectDirectory, ProjectSettings settings)
    {
        var path = Full(projectDirectory);
        Save([.. Load().Where(a => a.Path != path), new Approval(path, Fingerprint(settings), DateTimeOffset.UtcNow)]);
    }

    /// <summary>Withdraws <paramref name="projectDirectory"/>'s approval; false when it had none.</summary>
    public static bool Revoke(string projectDirectory)
    {
        var path = Full(projectDirectory);
        var all  = Load();
        if (all.All(a => a.Path != path)) return false;
        Save([.. all.Where(a => a.Path != path)]);
        return true;
    }

    private static string Full(string dir) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));

    private static List<Approval> Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Approval>>(File.ReadAllText(FilePath), Json) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void Save(List<Approval> approvals)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(approvals, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, FilePath, overwrite: true);
    }
}
