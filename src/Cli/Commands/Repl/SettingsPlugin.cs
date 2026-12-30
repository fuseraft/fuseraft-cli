using System.ComponentModel;
using System.Text;
using System.Text.Json;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Storage;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>Lets the chat model read the global and project settings and change them, with the user approving every change.</summary>
/// <param name="approve">Shows the user the changes and returns whether to save them; asked whether or not approvals are on.</param>
/// <param name="saved">Given the global changes once saved, so the chat can use the ones it reads as it goes.</param>
/// <param name="projectDirectory">The folder whose <c>.fuseraft/settings.json</c> is the project's; null offers no project scope.</param>
/// <param name="projectSaved">Given the project keys once saved, applies what it can to the chat and returns those keys.</param>
/// <param name="mcpChanged">Given a saved MCP server whose settings changed, connects or disconnects it and says what happened.</param>
public sealed class SettingsPlugin(
    Func<string, Task<bool>> approve,
    Action<IReadOnlyList<KeyValuePair<string, string>>>? saved = null,
    string? projectDirectory = null,
    Func<IReadOnlyCollection<string>, Task<IReadOnlySet<string>>>? projectSaved = null,
    Func<string, Task<string>>? mcpChanged = null)
{
    // Read from the session's config as the chat goes (ReplSessionContext.Limits, ContextTokenBudget, MemoryModel, …).
    internal static readonly HashSet<string> LiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "repl.contextBudget", "repl.autoTitle", "repl.autoCompact", "repl.autoCompactThreshold", "repl.compactPreserveTailRatio",
        "repl.maxConsecutiveToolFailures", "repl.maxStreamRetries", "repl.maxTodoNudges", "repl.maxTurnInputTokens",
        "repl.resumeReplayTurns", "memory.model", "memory.provider", "memory.endpoint", "memory.apiKeyEnvVar",
        "repl.showReasoning", "repl.tips", "repl.persistReasoning", "goal.maxIterations", "goal.maxTokenBudget", "goal.judgeModel",
    };

    // Loosen a protection, or change where requests, keys or traces go: the approval prompt says so.
    internal static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "repl.yolo", "repl.safeMode", "repl.approvalPolicy", "repl.hitlAutoApproveReadOnly", "repl.sandbox", "repl.sandboxImage",
        "repl.sandboxNetwork", "repl.plugins", "repl.disabledTools", "provider.endpoint", "provider.type", "provider.apiKeyEnvVar",
        "memory.endpoint", "memory.apiKeyEnvVar", "subagent.endpoint", "subagent.apiKeyEnvVar", "telemetry.otlpEndpoint",
        "shell.inheritEnv", "shell.excludeEnv", "shell.excludeSecretEnv",
    };

    // A project's keys that cost money, send requests elsewhere or loosen a protection (the rest only tighten one).
    internal static readonly HashSet<string> ProjectSensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "provider.modelId", "repl.approvalPolicy", "repl.plugins", "subagent.model", "memory.model",
        "security.fileSystemDeny", "security.shellDeny", "security.denyCredentialFiles",
    };

    private const string ScopeDescription =
        "global (default): your ~/.fuseraft/settings.json, for every chat. project: this folder's .fuseraft/settings.json, " +
        "which is shared with anyone who uses the project if it's committed, and takes only a few keys.";

    [Description(
        "List fuseraft's settings with each one's current value, default, allowed values " +
        "and what it does. Run it before settings_set to find the right key.")]
    public string List(
        [Description("Only settings whose key or description contains this text, e.g. subagent or theme. Empty lists all.")]
        string filter = "",
        [Description(ScopeDescription)]
        string scope = "global")
    {
        if (ScopeError(scope) is { } scopeError) return $"[ERROR] {scopeError}";
        if (IsProject(scope)) return ListProject(filter);
        var config = UserConfigStore.Load().Config ?? new UserConfig();
        var sb = new StringBuilder();
        foreach (var info in SettingsCatalog.AllFor(config))
        {
            if (filter.Length > 0 && !info.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && !info.Description.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            sb.Append(info.Key).Append(" = ").Append(Shown(info, info.Read(config)) ?? "(unset)");
            var hints = new List<string> { info.Kind.ToString().ToLowerInvariant() };
            if (info.Choices is { } choices) hints.Add(string.Join("|", choices));
            if (info.Min is { } min) hints.Add($"min {min}");
            if (info.Max is { } max) hints.Add($"max {max}");
            if (info.Default is { } d) hints.Add($"default {d}");
            if (LiveKeys.Contains(info.Key)) hints.Add("applies at once");
            sb.Append(" [").Append(string.Join("; ", hints)).Append("] ").AppendLine(info.Description);
        }
        if (sb.Length == 0) return $"No setting matches '{filter}'. Call settings_list with an empty filter to see them all.";
        sb.Append($"Also {SettingsCatalog.HeaderPrefix}<name> for a header sent to provider.endpoint.");
        return sb.ToString();
    }

    [Description(
        "Change fuseraft's settings. The user sees every change and approves it before anything is saved. " +
        "Use the keys settings_list gives for the same scope. API keys can't be set here.")]
    public async Task<string> SetAsync(
        [Description("JSON object of key to new value, e.g. {\"repl.theme\":\"light\",\"subagent.exploreMaxIterations\":40}. \"\" resets a key to its default.")]
        string changesJson,
        [Description(ScopeDescription)]
        string scope = "global")
    {
        if (ScopeError(scope) is { } scopeError) return $"[ERROR] {scopeError}";
        if (Parse(changesJson, out var error) is not { } changes) return $"[ERROR] {error}";
        if (IsProject(scope)) return await SetProjectAsync(projectDirectory!, changes);

        var before = UserConfigStore.Load().Config ?? new UserConfig();
        var after  = UserConfigStore.Load().Config ?? new UserConfig();
        var errors = new List<string>();
        foreach (var (key, value) in changes)
        {
            if (key.Equals("provider.apiKey", StringComparison.OrdinalIgnoreCase))
                errors.Add("provider.apiKey: API keys are never stored in settings. Ask the user to run fuseraft keychain --set.");
            else if (SettingsSetCommand.Apply(after, key, value) is { } problem)
                errors.Add($"{key}: {problem}");
        }
        if (errors.Count > 0)
            return "[ERROR] Nothing was saved:\n" + string.Join("\n", errors.Select(e => "- " + e)) + "\nCall settings_list for keys and allowed values.";

        var lines   = new List<string>();
        var changed = new List<KeyValuePair<string, string>>();
        foreach (var (key, value) in changes)
        {
            var info = SettingsCatalog.Find(key)!;
            // Unset and set to its default are the same setting.
            var (old, now) = (info.Read(before) ?? info.Default, info.Read(after) ?? info.Default);
            if (old == now) continue;
            changed.Add(new(info.Key, value));
            var note = SensitiveKeys.Contains(info.Key) || SettingsCatalog.HeaderName(info.Key) is not null || OpensMcp(info.Key, old, now)
                ? "  ⚠ loosens a protection or changes where requests go" : "";
            lines.Add($"    {info.Key}: {old ?? "(unset)"} → {now ?? "(unset)"}{note}");
        }
        if (changed.Count == 0) return "Every setting already has that value; nothing changed.";

        if (!await approve($"Save to {UserConfigStore.ConfigPath}:\n{string.Join("\n", lines)}"))
            return "[DENIED] The user declined the change; nothing was saved. Don't try again unless they ask.";

        // Read again: the file may have changed while the user was deciding.
        var config = UserConfigStore.Load().Config ?? new UserConfig();
        foreach (var (key, value) in changed)
            if (SettingsSetCommand.Apply(config, key, value) is { } problem)
                return $"[ERROR] {key}: {problem} Nothing was saved.";
        UserConfigStore.Save(config);
        saved?.Invoke(changed);

        var result = new StringBuilder($"Saved to {UserConfigStore.ConfigPath}:\n");
        foreach (var (key, _) in changed)
        {
            var info = SettingsCatalog.Find(key)!;
            var live = LiveKeys.Contains(key) || (mcpChanged is not null && SettingsCatalog.McpKey(key) is not null);
            result.Append("- ").Append(key).Append(" = ").Append(Shown(info, info.Read(config)) ?? $"(default{(info.Default is { } d ? $": {d}" : "")})")
                  .AppendLine(live ? " (applies now)" : " (applies the next time fuseraft starts)");
        }
        if (mcpChanged is not null)
            foreach (var server in changed.Select(c => SettingsCatalog.McpKey(c.Key)?.Server).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
                result.AppendLine(await mcpChanged(server) + " Its tools change from the next turn.");
        return result.ToString().TrimEnd();
    }

    // Starts a server, or offers a tool it didn't offer before; turning one off or hiding a tool only narrows.
    private static bool OpensMcp(string key, string? old, string? now)
    {
        static HashSet<string> Names(string? list) =>
            new((list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
        return SettingsCatalog.McpKey(key)?.Field switch
        {
            "enabled"       => now == "true",
            "enabledTools"  => now is null || old is not null && !Names(now).IsSubsetOf(Names(old)),
            "disabledTools" => !Names(old).IsSubsetOf(Names(now)),
            _               => false,
        };
    }

    private static bool IsProject(string scope) => scope.Trim().Equals("project", StringComparison.OrdinalIgnoreCase);

    private string? ScopeError(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "" or "global" => null,
        "project" when projectDirectory is null => "This chat has no project folder, so only scope global is available.",
        "project" => null,
        _ => $"scope must be global or project, not '{scope}'.",
    };

    private string ListProject(string filter)
    {
        var (settings, problems) = ProjectSettings.Load(projectDirectory!);
        var sb = new StringBuilder($"{Path.Combine(projectDirectory!, ProjectSettings.FileName)}:\n");
        foreach (var problem in problems) sb.Append("! ").AppendLine(problem);
        var keys = SettingsSetCommand.ProjectKeys.Concat(settings.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase).Select(h => SettingsCatalog.HeaderPrefix + h));
        foreach (var key in keys.Where(k => filter.Length == 0 || k.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            var value = SettingsSetCommand.ReadProjectSetting(settings, key);
            sb.Append(key).Append(" = ").Append(value is not null && SettingsCatalog.HeaderName(key) is not null ? "(set)" : value ?? "(unset)");
            sb.AppendLine(ProjectSensitiveKeys.Contains(key) || SettingsCatalog.HeaderName(key) is not null
                ? " [waits for the user's approval of the file before it's used]" : "");
        }
        sb.Append($"Also {SettingsCatalog.HeaderPrefix}<name> for a header. A project can only make repl.sandbox stricter (container) " +
                  "and repl.maxTurnInputTokens lower than the user's own. Lists are comma-separated.");
        return sb.ToString();
    }

    private async Task<string> SetProjectAsync(string cwd, List<KeyValuePair<string, string>> changes)
    {
        if (SettingsSetCommand.ProjectFileProblem(cwd) is { } fileError) return $"[ERROR] {fileError} Nothing was saved.";
        var (before, _) = ProjectSettings.Load(cwd);
        var (after, chainError) = Chain(before, changes);
        if (chainError is not null) return chainError;

        var lines   = new List<string>();
        var changed = new List<KeyValuePair<string, string>>();
        foreach (var (key, value) in changes)
        {
            var name = ProjectKeyName(key);
            var (old, now) = (SettingsSetCommand.ReadProjectSetting(before, name), SettingsSetCommand.ReadProjectSetting(after!, name));
            if (old == now) continue;
            changed.Add(new(name, value));
            var note = ProjectSensitiveKeys.Contains(name) || SettingsCatalog.HeaderName(name) is not null
                ? "  ⚠ costs money, sends requests elsewhere or loosens a protection" : "";
            lines.Add($"    {name}: {old ?? "(unset)"} → {now ?? "(unset)"}{note}");
        }
        if (changed.Count == 0) return "Every setting already has that value; nothing changed.";

        var path = Path.Combine(cwd, ProjectSettings.FileName);
        if (!await approve($"Save to {path} (this project's settings, used by everyone who has the file):\n{string.Join("\n", lines)}"))
            return "[DENIED] The user declined the change; nothing was saved. Don't try again unless they ask.";

        if (SettingsSetCommand.ProjectFileProblem(cwd) is { } changedError) return $"[ERROR] {changedError} Nothing was saved.";
        var (current, _) = ProjectSettings.Load(cwd);
        var (final, lateError) = Chain(current, changed);
        if (lateError is not null) return lateError;
        var used = SettingsSetCommand.SaveProjectSettings(cwd, current, final!);
        var live = projectSaved is null ? new HashSet<string>() : await projectSaved([.. changed.Select(c => c.Key)]);

        var result = new StringBuilder($"Saved to {path}:\n");
        foreach (var (key, value) in changed)
            result.Append("- ").Append(key).Append(" = ")
                  .Append(string.IsNullOrEmpty(value) ? "(removed)" : SettingsCatalog.HeaderName(key) is not null ? "(set)" : value)
                  .AppendLine(live.Contains(key)
                      ? " (applies in this chat from the next turn)"
                      : key.Equals("repl.safeMode", StringComparison.OrdinalIgnoreCase) && !string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                          ? " (applies the next time fuseraft starts here; this chat stays in safe mode until the user runs /safe-mode off)"
                          : " (applies the next time fuseraft starts here)");
        if (!used)
            result.Append("The user hasn't approved this project's settings, so the ones that wait for approval aren't used until they run fuseraft settings trust.");
        return result.ToString().TrimEnd();
    }

    // Applies every change in order: a key can't be set past an earlier one's error.
    private static (ProjectSettings? After, string? Error) Chain(ProjectSettings start, IEnumerable<KeyValuePair<string, string>> changes)
    {
        var errors = new List<string>();
        var current = start;
        foreach (var (key, value) in changes)
        {
            if (key.Equals("provider.apiKey", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("provider.apiKey: API keys are never stored in settings. Ask the user to run fuseraft keychain --set.");
                continue;
            }
            var (next, _, error) = SettingsSetCommand.ChangeProjectSetting(current, key, value);
            if (error is not null) errors.Add($"{key}: {error}");
            else current = next!;
        }
        return errors.Count > 0
            ? (null, "[ERROR] Nothing was saved:\n" + string.Join("\n", errors.Select(e => "- " + e)) + "\nCall settings_list with scope project for its keys.")
            : (current, null);
    }

    private static string ProjectKeyName(string key) =>
        SettingsCatalog.HeaderName(key) is { } header ? SettingsCatalog.HeaderPrefix + header
            : SettingsSetCommand.ProjectKeys.FirstOrDefault(k => k.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase)) ?? key.Trim();

    // A header's value can be a token, and what this tool returns goes to the model's provider.
    private static string? Shown(SettingInfo info, string? value) =>
        value is not null && SettingsCatalog.HeaderName(info.Key) is not null ? "(set)" : value;

    private static List<KeyValuePair<string, string>>? Parse(string json, out string error)
    {
        error = "changesJson must be a JSON object of setting key to value, e.g. {\"repl.theme\":\"light\"}.";
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { return null; }
        if (root.ValueKind != JsonValueKind.Object) return null;

        var changes = new List<KeyValuePair<string, string>>();
        foreach (var p in root.EnumerateObject())
        {
            var value = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString()!,
                JsonValueKind.Null   => "",
                JsonValueKind.Array  => string.Join(",", p.Value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())),
                _                    => p.Value.GetRawText(),
            };
            changes.Add(new(p.Name.Trim(), value));
        }
        if (changes.Count == 0) { error = "changesJson has no settings in it."; return null; }
        return changes;
    }
}
