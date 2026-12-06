using System.Text.Json;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// "Always" and "never" answers to the REPL's HITL approvals, and what each one covers:
/// <list type="bullet">
/// <item>A shell command: "always" covers commands using the same programs. Saved for the workspace, so later sessions
/// don't ask again, unless one of them can run any code (a shell, an interpreter, <c>eval</c>), which lasts this session
/// only. "Never" is offered for a command that runs one program, and blocks every command using it; it is always saved.
/// Neither is offered when the command can't be read with confidence, sets environment variables first, or runs a
/// program by path.</item>
/// <item>A file write inside the workspace: "always" covers all file writes there, this session only, since seeing each
/// diff is the point of asking. No "never".</item>
/// <item>A FileSystem action (delete, move, copy, ...) inside the workspace: every call to that action, this session
/// only, for the same reason.</item>
/// <item>A Git, Http or MCP action: every call to that tool (<c>git_commit</c>, <c>http_post</c>), saved for the
/// workspace.</item>
/// </list>
/// A "never" wins over any "always", and holds with HITL off too (see <see cref="ShellDenied"/> and
/// <see cref="ToolDenied"/>): it is the user's own rule, not a prompt. Neither answer is offered for, or applied to, a
/// sandbox-escape grant, which is a decision of its own.
/// <para>
/// With an approval policy set (<see cref="ReplApprovalPolicy"/>), a call that would be asked about is first judged
/// against it; the policy can only skip the prompt, never allow what a "never" blocks.
/// </para>
/// </summary>
internal sealed class ReplApprovals(ReplApprovalStore? store, string workspace, ReplApprovalPolicy? policy = null)
{
    /// <summary>The note on an "always" or "never" label that will be saved for the workspace.</summary>
    internal const string SavedNote = " (saved for this directory)";

    static readonly HashSet<string> RunsAnyCodePrograms = new(StringComparer.Ordinal)
    {
        "sh", "bash", "zsh", "dash", "ksh", "fish", "python", "python3", "perl", "ruby", "node", "php", "deno", "bun",
        "cmd", "powershell", "pwsh", "eval", "source", ".", "env", "xargs", "exec", "npx", "bunx", "uvx",
    };

    readonly Lock _lock = new();
    readonly HashSet<string> _programs = new(store?.Load().Programs ?? [], StringComparer.Ordinal);
    readonly HashSet<string> _tools = new(store?.Load().Tools ?? [], StringComparer.Ordinal);
    readonly HashSet<string> _deniedPrograms = new(store?.Load().DeniedPrograms ?? [], StringComparer.Ordinal);
    readonly HashSet<string> _deniedTools = new(store?.Load().DeniedTools ?? [], StringComparer.Ordinal);
    readonly HashSet<string> _sessionActions = new(StringComparer.Ordinal);
    readonly HashSet<string> _sessionDeniedActions = new(StringComparer.Ordinal);
    bool _writes;

    /// <summary>The store saved answers go to, for /approvals.</summary>
    public ReplApprovalStore? Store => store;

    /// <summary>The approval policy calls are judged against before asking, if one is set.</summary>
    public ReplApprovalPolicy? Policy => policy;

    /// <summary>What "always" and "never" cover now: what is saved, and what lasts only this session.</summary>
    public ApprovalsSummary Describe()
    {
        var saved = store?.Load() ?? new ReplApprovalStore.Saved();
        lock (_lock)
        {
            List<string> session = [.. _programs.Where(p => !saved.Programs.Contains(p)).Order().Select(p => $"always: commands using {p}")];
            session.AddRange(_tools.Where(t => !saved.Tools.Contains(t)).Order().Select(t => $"always: all {t} calls"));
            session.AddRange(_sessionActions.Order().Select(a => $"always: all {a} calls in the workspace"));
            if (_writes) session.Add("always: all file writes in the workspace");
            session.AddRange(_sessionDeniedActions.Order().Select(a => $"never: {a} calls in the workspace"));
            return new([.. saved.Programs], [.. saved.Tools], [.. saved.DeniedPrograms], [.. saved.DeniedTools], session);
        }
    }

    /// <summary>Forgets every "always" and "never" answer, saved or from this session.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _programs.Clear();
            _tools.Clear();
            _deniedPrograms.Clear();
            _deniedTools.Clear();
            _sessionActions.Clear();
            _sessionDeniedActions.Clear();
            _writes = false;
        }
        store?.Clear();
    }

    /// <summary>
    /// Whether a "never" blocks <paramref name="command"/>: it runs a program the user said never to. Where the command
    /// can run code the parse can't see (<c>bash -c "…"</c>, <c>eval</c>, <c>$(…)</c>, <c>xargs</c>), naming the
    /// program anywhere in it is enough.
    /// </summary>
    public bool ShellDenied(string command)
    {
        string[] denied;
        lock (_lock)
        {
            if (_deniedPrograms.Count == 0) return false;
            denied = [.. _deniedPrograms];
        }
        var commands = DangerousCommandDetector.EnumerateCommands(command);
        if (commands is not null && commands.Any(c => denied.Contains(c.Name))) return true;
        var opaque = commands is null || commands.Any(c => RunsAnyCodePrograms.Contains(c.Name));
        return opaque && denied.Any(p => NamesProgram(command, p));
    }

    static bool NamesProgram(string text, string program) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            DangerousCommandDetector.Normalize(text).ToLowerInvariant(),
            $@"(?<![A-Za-z0-9_.\-]){System.Text.RegularExpressions.Regex.Escape(program)}(?![A-Za-z0-9_\-])");

    /// <summary>Whether a "never" blocks this tool action.</summary>
    public bool ToolDenied(string plugin, string action, string detail)
    {
        if (detail.Contains(IncludedRootsState.EscapeMarker, StringComparison.Ordinal)) return false;
        lock (_lock)
            return plugin == "FileSystem"
                ? detail.Split(" → ").All(IsInside) && _sessionDeniedActions.Contains(action)
                : _deniedTools.Contains(action);
    }

    public async Task<bool> ShellAsync(string command, Func<ApprovalOffer, Task<ApprovalAnswer>> ask)
    {
        if (ShellDenied(command)) return false;
        var programs = Programs(command);
        lock (_lock)
            if (programs is { Count: > 0 } && programs.All(_programs.Contains))
                return true;
        if (await JudgeAsync("shell command", command) is not { } reason) return true;

        var save = store is not null && programs is { Count: > 0 } && !programs.Any(RunsAnyCodePrograms.Contains);
        var offer = new ApprovalOffer(
            Always: programs is { Count: > 0 } ? $"commands using {string.Join(", ", programs.Order())}{(save ? SavedNote : "")}" : null,
            Never: programs is { Count: 1 } ? $"commands using {programs.Single()}{(store is not null ? SavedNote : "")}" : null,
            Reason: reason.Length > 0 ? reason : null);
        var answer = await ask(offer);
        if (answer == ApprovalAnswer.Always && programs is { Count: > 0 })
        {
            lock (_lock) _programs.UnionWith(programs);
            if (save) store!.Add(programs: programs);
        }
        if (answer == ApprovalAnswer.Never && programs is { Count: 1 })
        {
            lock (_lock) _deniedPrograms.UnionWith(programs);
            store?.Add(deniedPrograms: programs);
        }
        return answer is ApprovalAnswer.Yes or ApprovalAnswer.Always;
    }

    public async Task<bool> FileWriteAsync(string path, Func<ApprovalOffer, Task<ApprovalAnswer>> ask, string? summary = null)
    {
        var inside = IsInside(path);
        lock (_lock)
            if (inside && _writes)
                return true;
        if (await JudgeAsync("file write", summary ?? path) is not { } reason) return true;

        var answer = await ask(new ApprovalOffer(
            Always: inside ? "all file writes in the workspace, this session" : null,
            Reason: reason.Length > 0 ? reason : null));
        if (answer == ApprovalAnswer.Always && inside)
            lock (_lock) _writes = true;
        return answer is ApprovalAnswer.Yes or ApprovalAnswer.Always;
    }

    public async Task<bool> ToolActionAsync(string plugin, string action, string detail, Func<ApprovalOffer, Task<ApprovalAnswer>> ask)
    {
        // A sandbox escape comes through the same callback; neither "always" nor "never" nor the policy covers one.
        if (detail.Contains(IncludedRootsState.EscapeMarker, StringComparison.Ordinal))
            return await ask(ApprovalOffer.None) is ApprovalAnswer.Yes or ApprovalAnswer.Always;
        if (ToolDenied(plugin, action, detail)) return false;

        var fileSystem = plugin == "FileSystem";
        // An action's detail is a resolved path, or "src → dst" (or "path → mode"): every part has to be inside.
        var offered = !fileSystem || detail.Split(" → ").All(IsInside);
        lock (_lock)
            if (offered && (fileSystem ? _sessionActions : _tools).Contains(action))
                return true;
        if (await JudgeAsync($"{plugin} action", $"{action}: {detail}") is not { } reason) return true;

        var save = !fileSystem && store is not null;
        var offer = !offered
            ? new ApprovalOffer(Reason: reason.Length > 0 ? reason : null)
            : new ApprovalOffer(
                Always: fileSystem ? $"all {action} calls in the workspace, this session" : $"all {action} calls{(save ? SavedNote : "")}",
                Never: fileSystem ? $"{action} calls in the workspace, this session" : $"all {action} calls{(save ? SavedNote : "")}",
                Reason: reason.Length > 0 ? reason : null);
        var answer = await ask(offer);
        if (answer == ApprovalAnswer.Always && offered)
        {
            lock (_lock) (fileSystem ? _sessionActions : _tools).Add(action);
            if (save) store!.Add(tool: action);
        }
        if (answer == ApprovalAnswer.Never && offered)
        {
            lock (_lock) (fileSystem ? _sessionDeniedActions : _deniedTools).Add(action);
            if (save) store!.Add(deniedTool: action);
        }
        return answer is ApprovalAnswer.Yes or ApprovalAnswer.Always;
    }

    // Null when the policy says the call needs no approval, so the prompt is skipped. Otherwise the reason to show with
    // the prompt: the policy's, or "" when there is no policy.
    async Task<string?> JudgeAsync(string kind, string call)
    {
        if (policy is not { Active: true }) return "";
        var verdict = await policy.JudgeAsync(kind, call);
        return verdict.RequiresApproval ? verdict.Reason : null;
    }

    /// <summary>
    /// The programs a shell command runs, for "always": every simple command's name except <c>cd</c>, which only moves
    /// the ones after it. Null when "always" can't be offered for it: the command can't be read with confidence, one of
    /// its commands sets environment variables first (<c>LD_PRELOAD=… ls</c>), or runs a program by path (<c>./ls</c>).
    /// </summary>
    internal static IReadOnlySet<string>? Programs(string command)
    {
        if (DangerousCommandDetector.EnumerateCommands(command) is not { Count: > 0 } commands)
            return null;
        if (commands.Any(c => c.HasEnvironmentAssignment || c.Text.Contains('/') || c.Text.Contains('\\')))
            return null;
        var programs = commands.Select(c => c.Name).Where(n => n != "cd").ToHashSet(StringComparer.Ordinal);
        return programs.Count > 0 ? programs : null;
    }

    bool IsInside(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path, workspace).StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }
}

/// <summary>What /approvals lists: saved "always" and "never" answers, and the ones that last this session only.</summary>
internal sealed record ApprovalsSummary(
    IReadOnlyList<string> Programs, IReadOnlyList<string> Tools,
    IReadOnlyList<string> DeniedPrograms, IReadOnlyList<string> DeniedTools,
    IReadOnlyList<string> Session)
{
    public bool IsEmpty => Programs.Count + Tools.Count + DeniedPrograms.Count + DeniedTools.Count + Session.Count == 0;
}

/// <summary>
/// "Always" and "never" answers saved per workspace in <c>~/.fuseraft/approvals.json</c>: programs for shell commands,
/// and Git, Http and MCP tools. The file belongs to the user, so a cloned project can't grant itself anything.
/// </summary>
internal sealed class ReplApprovalStore(string path, string workspace)
{
    public sealed class Saved
    {
        public SortedSet<string> Programs { get; set; } = new(StringComparer.Ordinal);

        public SortedSet<string> Tools { get; set; } = new(StringComparer.Ordinal);

        public SortedSet<string> DeniedPrograms { get; set; } = new(StringComparer.Ordinal);

        public SortedSet<string> DeniedTools { get; set; } = new(StringComparer.Ordinal);
    }

    public static ReplApprovalStore ForWorkspace(string workspace) =>
        new(Path.Combine(FuseraftPaths.GlobalRoot, "approvals.json"), Path.GetFullPath(workspace));

    public string FilePath => path;

    public Saved Load() => Read().GetValueOrDefault(workspace) ?? new();

    /// <summary>Merges into what is on disk, so two sessions in the same directory don't overwrite each other.</summary>
    public void Add(IEnumerable<string>? programs = null, string? tool = null,
        IEnumerable<string>? deniedPrograms = null, string? deniedTool = null)
    {
        lock (Gate)
        {
            var all = Read();
            var saved = all.GetValueOrDefault(workspace) ?? new();
            saved.Programs.UnionWith(programs ?? []);
            if (tool is not null)
                saved.Tools.Add(tool);
            saved.DeniedPrograms.UnionWith(deniedPrograms ?? []);
            if (deniedTool is not null)
                saved.DeniedTools.Add(deniedTool);
            all[workspace] = saved;
            Write(all);
        }
    }

    public void Clear()
    {
        lock (Gate)
        {
            var all = Read();
            if (all.Remove(workspace))
                Write(all);
        }
    }

    static readonly Lock Gate = new();

    Dictionary<string, Saved> Read()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, Saved>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    void Write(Dictionary<string, Saved> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(all, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // An answer that can't be saved still holds for this session.
        }
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}
