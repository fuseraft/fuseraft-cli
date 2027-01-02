using System.Runtime.InteropServices;

namespace fuseraft.Core;

/// <summary>
/// Central registry of all .fuseraft directory paths used by fuseraft-cli.
/// </summary>
public static class FuseraftPaths
{
    // Global (~/.fuseraft/)
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>
    /// Environment variable that, when set, relocates the global <c>~/.fuseraft</c> root
    /// (config, sessions, keychain fallback, logs, scratchpad, skills, memory, etc.) to an
    /// arbitrary directory — e.g. a network share or mapped drive. Useful when the OS home
    /// directory is not durable across sessions (roaming/ephemeral profiles, RDS/VDI pools
    /// that assign a random machine per connection). Project-local <c>.fuseraft/</c> paths
    /// (relative to the current working directory) are unaffected.
    /// </summary>
    public const string HomeOverrideEnvVar = "FUSERAFT_HOME";

    public static string GlobalRoot
    {
        get
        {
            var overridePath = Environment.GetEnvironmentVariable(HomeOverrideEnvVar);
            if (string.IsNullOrWhiteSpace(overridePath))
                return Path.Combine(Home, ".fuseraft");

            overridePath = overridePath.Trim();
            if (overridePath.StartsWith("~/") || overridePath == "~")
                overridePath = overridePath.Length > 2 ? Path.Combine(Home, overridePath[2..]) : Home;
            return Path.GetFullPath(overridePath);
        }
    }

    public static string GlobalConfig     => Path.Combine(GlobalRoot, "settings.json");
    /// <summary>The global config's name before it became <c>settings.json</c>; <see cref="MigrateGlobalConfig"/> renames it.</summary>
    public static string LegacyGlobalConfig => Path.Combine(GlobalRoot, "config");

    /// <summary>
    /// The global config to read: <see cref="GlobalConfig"/>, after renaming a leftover <see cref="LegacyGlobalConfig"/>
    /// to it. When both exist, <c>settings.json</c> wins and <c>config</c> is left alone. If the rename fails (a read-only
    /// home, say), the old file is read where it is.
    /// </summary>
    public static string MigrateGlobalConfig()
    {
        var current = GlobalConfig;
        var legacy  = LegacyGlobalConfig;
        if (File.Exists(current) || !File.Exists(legacy)) return current;
        try
        {
            File.Move(legacy, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another process may have renamed it first.
            return File.Exists(current) ? current : legacy;
        }
    }
    public static string GlobalKeyFile    => Path.Combine(GlobalRoot, ".key");
    public static string GlobalSessions     => Path.Combine(GlobalRoot, "sessions");
    public static string GlobalReplSessions => Path.Combine(GlobalRoot, "repl-sessions");
    public static string GlobalCrashDumps => Path.Combine(GlobalRoot, "crashdump");
    public static string GlobalScratchpad => Path.Combine(GlobalRoot, "scratchpad");
    public static string GlobalSkills      => Path.Combine(GlobalRoot, "skills");
    public static string GlobalTemplates   => Path.Combine(GlobalRoot, "templates");

    // Roots of the ephemeral/generated global subtrees — used by `fuseraft nuke` to enumerate
    // and clear everything that is reproducible at runtime. Config, the key file, schedule
    // definitions, and skills are deliberately never covered by these roots.
    public static string GlobalLogsRoot      => Path.Combine(GlobalRoot, "logs");
    public static string GlobalMemoryRoot    => Path.Combine(GlobalRoot, "memory");
    public static string GlobalKnowledgeRoot => Path.Combine(GlobalRoot, "knowledge");
    public static string GlobalStateRoot     => Path.Combine(GlobalRoot, "state");
    public static string GlobalSnapshotsRoot => Path.Combine(GlobalRoot, "snapshots");

    // Centralized temp directory — all fuseraft-generated temp files land here.
    public static string SystemTempRoot => Path.Combine(Path.GetTempPath(), "fuseraft");

    public static string NewTempFile(string prefix, string ext)
    {
        Directory.CreateDirectory(SystemTempRoot);
        return Path.Combine(SystemTempRoot, $"{prefix}_{Guid.NewGuid():N}{ext}");
    }

    public static string NewTempDir()
    {
        var path = Path.Combine(SystemTempRoot, $"session_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    // Path utilities

    /// <summary>
    /// Expands a leading <c>~</c> to the user home directory and returns an absolute,
    /// normalized path. Equivalent to <c>Path.GetFullPath(ExpandHome(path))</c>.
    /// </summary>
    public static string ExpandPath(string path)
    {
        if (path == "~/.fuseraft" || path.StartsWith("~/.fuseraft/", StringComparison.Ordinal))
            return Path.GetFullPath(GlobalRoot + path["~/.fuseraft".Length..]);
        if (path.StartsWith("~/") || path == "~")
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.GetFullPath(path.Length > 2 ? Path.Combine(home, path[2..]) : home);
        }
        return Path.GetFullPath(path);
    }

    /// <summary>
    /// <paramref name="path"/> with a leading <c>~</c> expanded, otherwise as it is. Only a shell does that, and not for
    /// <c>--output=~/x</c>; written to as it is, the path makes a folder named <c>~</c> in the project.
    /// </summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? ExpandTilde(string? path) =>
        path is not null && (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)) ? ExpandPath(path) : path;

    public static string GlobalSkillsIndex              => Path.Combine(GlobalRoot, "skills", "index.db");
    public static string GlobalSkillCurationLog         => Path.Combine(GlobalRoot, "skill-curation.jsonl");
    public static string GlobalSchedule                 => Path.Combine(GlobalRoot, "schedule");
    public static string GlobalMemoryRepl               => Path.Combine(GlobalRoot, "memory", "repl");
    public static string GlobalMemoryAgent(string name) => Path.Combine(GlobalRoot, "memory", "agents", name);

    // ── Project-local (.fuseraft/ relative to CWD) — user-authored, all tracked by git ──

    // artifacts/ — non-session-scoped outputs (local, agent-generated per run)
    public const string LocalTestReport           = ".fuseraft/artifacts/test-report.json";
    public const string LocalAuditFindings        = ".fuseraft/artifacts/audit-findings.json";
    public const string LocalRemediationPlan      = ".fuseraft/artifacts/remediation-plan.json";
    public const string LocalOpsPlan              = ".fuseraft/artifacts/ops-plan.yaml";

    // data/ — data engineering outputs (local, agent-generated per run)
    public const string LocalDataRoot             = ".fuseraft/data";
    public const string LocalDataManifest         = ".fuseraft/data/manifest.json";
    public const string LocalDataAnalysisResults  = ".fuseraft/data/analysis-results.json";

    // docs/ (supplemental) — structured review artifacts
    public const string LocalResearchFindings     = ".fuseraft/docs/research-findings.md";
    public const string LocalResearchReview       = ".fuseraft/docs/research-review.json";
    public const string LocalDebatePosition       = ".fuseraft/docs/position.md";
    public const string LocalDebateSummary        = ".fuseraft/docs/debate-summary.md";
    public const string LocalDebateVerdict        = ".fuseraft/docs/verdict.md";

    // ── Global project-scoped runtime paths (~/.fuseraft/) — keyed by {project_slug} ──
    // These are templates; expand with ExpandProjectPaths(path, slug) or
    // ExpandSessionPaths(path, sessionId, slug). ExpandSessionId also auto-expands
    // {project_slug} from CWD so existing callers work without change.
    //
    // NOTE: every constant below is prefixed "Local" but resolves under the GLOBAL
    // ~/.fuseraft/ home (see the "~/.fuseraft/..." literal in each value), not the CWD-relative
    // .fuseraft/ used by the small handful of genuinely project-local constants above this
    // section (LocalTestReport, LocalContext, etc.). The "Local" prefix here refers to being
    // scoped to *this* project (via {project_slug}), not to the filesystem location — a name
    // collision with the other, truly CWD-relative "Local*" constants that predates this
    // section split. A rename was intentionally not done here (100+ call sites across the
    // codebase); this note exists so the distinction isn't lost.

    // logs/ — project diagnostics (not session-specific)
    public const string LocalLogs                 = "~/.fuseraft/logs/{project_slug}";
    // REPL events are split one file per session (see ExpandSessionPaths) so a single
    // long-lived project directory never accumulates one ever-growing shared file.
    public const string LocalReplEventsDir        = "~/.fuseraft/logs/{project_slug}/repl_events";
    public const string LocalReplEventsLog        = "~/.fuseraft/logs/{project_slug}/repl_events/{session_id}.jsonl";
    public const string LocalProviderErrors       = "~/.fuseraft/logs/{project_slug}/provider_errors.jsonl";
    public const string LocalAuditLog             = "~/.fuseraft/logs/{project_slug}/audit-chain.jsonl";
    public const string LocalAppLog               = "~/.fuseraft/logs/{project_slug}/app.log";

    // state/ — runtime state the project's sessions share on purpose (see docs/concurrency.md)
    public const string LocalState                = "~/.fuseraft/state/{project_slug}";
    public const string LocalFileVersions         = "~/.fuseraft/state/{project_slug}/file_versions.json";
    // Where releases before v1.65.0 kept every session's change log and evidence graph; read only to resume those sessions.
    public const string LegacyChanges             = "~/.fuseraft/state/{project_slug}/changes.json";
    public const string LegacyEvidence            = "~/.fuseraft/state/{project_slug}/evidence.json";
    public const string LocalFileSummaries        = "~/.fuseraft/state/{project_slug}/summaries";
    public const string LocalCodeReplSessions     = "~/.fuseraft/state/{project_slug}/code-repl-sessions.json";

    // `fuseraft serve` — one daemon per project. The pidfile is project_slug-templated like
    // everything else under state/; the socket is NOT (see DaemonSocketPath below).
    public const string LocalDaemonPidFile        = "~/.fuseraft/state/{project_slug}/serve.pid";
    public const string LocalDaemonQueueFile      = "~/.fuseraft/state/{project_slug}/serve-queue.json";

    /// <summary>
    /// Directory for `fuseraft serve`'s Unix domain sockets. Deliberately flat and short —
    /// NOT nested under the per-project state/ tree — because AF_UNIX socket paths are capped
    /// at 108 bytes on Linux (92–104 on macOS/BSD via <c>sizeof(sockaddr_un.sun_path)</c>), and
    /// a {project_slug}-derived path (the full absolute project path with separators replaced)
    /// can easily exceed that for any moderately nested project directory. See
    /// <see cref="DaemonSocketPath"/>.
    /// </summary>
    public static string GlobalRunRoot => Path.Combine(GlobalRoot, "run");

    /// <summary>
    /// Per-project Unix domain socket path for `fuseraft serve`/`fuseraft attach`, named by a
    /// short hash of <paramref name="projectSlug"/> rather than the slug itself so the resulting
    /// path can never approach the platform's AF_UNIX length limit, regardless of how deeply
    /// nested the project directory is.
    /// </summary>
    public static string DaemonSocketPath(string projectSlug) =>
        Path.Combine(GlobalRunRoot, $"{ShortHash(projectSlug)}.sock");

    // Wide enough to make an accidental same-port collision between two unrelated projects
    // vanishingly unlikely, while staying comfortably clear of both the well-known port range
    // and the ephemeral range the OS hands out for outbound connections.
    private const int DaemonHttpPortRangeStart = 20_000;
    private const int DaemonHttpPortRangeSize  = 20_000;

    /// <summary>
    /// Deterministic per-project default for <c>fuseraft serve</c>'s MCP HTTP port, derived the
    /// same way as <see cref="DaemonSocketPath"/> so two daemons for two different projects can
    /// run concurrently without a fixed port colliding between them — a single hardcoded default
    /// (the previous behavior) meant starting a second `fuseraft serve` for a different project
    /// while one was already running elsewhere failed with an address-in-use error. Still
    /// overridable via <c>--http-port</c> for anyone who wants a stable, memorable address for a
    /// specific project.
    /// </summary>
    public static int DefaultDaemonHttpPort(string projectSlug)
    {
        var bytes  = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(projectSlug));
        var offset = BitConverter.ToUInt16(bytes, 0) % DaemonHttpPortRangeSize;
        return DaemonHttpPortRangeStart + offset;
    }

    private static string ShortHash(string input)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    // sessions/ — all session-scoped runtime data, keyed by {project_slug}/{session_id}
    public const string LocalSessions             = "~/.fuseraft/sessions/{project_slug}";
    public const string LocalEventsLog            = "~/.fuseraft/sessions/{project_slug}/{session_id}/events.jsonl";
    // Written next to LocalEventsLog (see OrchestratorBuilder.InitGovernanceKernel); this
    // template exists so `fuseraft log audit` can locate/describe the path without needing
    // the session's already-resolved events path.
    public const string LocalAuditChainLog        = "~/.fuseraft/sessions/{project_slug}/{session_id}/audit-chain.jsonl";
    public const string LocalIntents              = "~/.fuseraft/sessions/{project_slug}/{session_id}/intents.json";
    // A session's evidence and execution records: written only by the process that owns the session.
    public const string LocalChanges              = "~/.fuseraft/sessions/{project_slug}/{session_id}/changes.json";
    public const string LocalEvidence             = "~/.fuseraft/sessions/{project_slug}/{session_id}/evidence.json";
    public const string LocalExecutionState       = "~/.fuseraft/sessions/{project_slug}/{session_id}/execution-state.json";
    public const string LocalInvestigationLog     = "~/.fuseraft/sessions/{project_slug}/{session_id}/investigation-log.json";
    public const string LocalSessionOwnerLock     = "~/.fuseraft/sessions/{project_slug}/{session_id}/owner.lock";
    public const string LocalSessionOwner         = "~/.fuseraft/sessions/{project_slug}/{session_id}/owner.json";
    public const string LocalSessionContext       = "~/.fuseraft/sessions/{project_slug}/{session_id}/context_summary.md";
    public const string LocalSessionReadCache     = "~/.fuseraft/sessions/{project_slug}/{session_id}/read_cache.json";
    public const string LocalSessionToolArtifacts = "~/.fuseraft/sessions/{project_slug}/{session_id}/tool-results";
    public const string LocalBrief                = "~/.fuseraft/sessions/{project_slug}/{session_id}/brief.json";
    public const string LocalConventions          = "~/.fuseraft/sessions/{project_slug}/{session_id}/conventions.json";
    public const string LocalBrownfieldBrief      = "~/.fuseraft/sessions/{project_slug}/{session_id}/brief.brownfield.json";
    public const string LocalBriefReview          = "~/.fuseraft/sessions/{project_slug}/{session_id}/brief-review.json";
    public const string LocalPreflight            = "~/.fuseraft/sessions/{project_slug}/{session_id}/preflight.json";
    public const string LocalChatroom             = "~/.fuseraft/sessions/{project_slug}/{session_id}/chatroom.jsonl";
    public const string LocalSessionScratchpad    = "~/.fuseraft/sessions/{project_slug}/{session_id}/scratchpad";
    // /undo snapshots (REPL only) — pre-mutation blobs + manifest.jsonl for write_file/patch_file/delete_file.
    public const string LocalSessionUndoSnapshots = "~/.fuseraft/sessions/{project_slug}/{session_id}/undo";
    public const string LocalMemoryRefs           = "~/.fuseraft/sessions/{project_slug}/{session_id}/memory_refs.json";
    public const string LocalCtxViz               = "~/.fuseraft/sessions/{project_slug}/{session_id}/ctx_viz.html";

    // ── Global session log templates ──────────────────────────────────────────
    // Session logs (ctx_snapshots) live under ~/.fuseraft/logs/sessions/ organised as
    // {project_slug}/{session_id}/ so all projects share one root and sessions are
    // trivially filterable by project without scanning content. (Events used to have a
    // separate template here too, but every init template and tool always sets
    // Events.Path explicitly to LocalEventsLog above — that template was never actually
    // reachable, so EventsConfig.Path's own default now points at LocalEventsLog directly
    // instead of carrying a second, always-overridden path.)

    /// <summary>
    /// Template for the per-session context-window snapshot log under the global fuseraft home.
    /// Call <see cref="ExpandSessionPaths"/> to resolve both tokens.
    /// </summary>
    public const string GlobalCtxSnapshotsTemplate =
        "~/.fuseraft/logs/sessions/{project_slug}/{session_id}/ctx_snapshots.jsonl";

    /// <summary>
    /// Template for the per-session postmortem snapshot directory written when --snapshot is passed.
    /// Contains turns.jsonl (per-turn records) and manifest.json (run summary).
    /// Call <see cref="ExpandSessionPaths"/> to resolve both tokens.
    /// </summary>
    public const string GlobalPostmortemSnapshotTemplate =
        "~/.fuseraft/snapshots/{project_slug}/{session_id}";

    /// <summary>
    /// Converts an absolute project path to a filesystem-safe slug used as the
    /// project subdirectory under <c>~/.fuseraft/logs/sessions/</c>.
    /// Example: <c>/home/scs/github/fuseraft/brewer</c> → <c>home-scs-github-fuseraft-brewer</c>
    /// </summary>
    /// <summary>The save_file_summary cache for the project at <paramref name="projectRoot"/>: keyed by absolute path, so never in the project.</summary>
    public static string FileSummariesDir(string projectRoot) =>
        ExpandProjectPaths(LocalFileSummaries, ProjectSlug(Path.GetFullPath(projectRoot)));

    public static string ProjectSlug(string absolutePath)
    {
        var path = absolutePath;
        // Strip Windows drive letter ("C:") before normalising separators.
        if (path.Length >= 2 && path[1] == ':')
            path = path[2..];
        return path
            .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Replace(Path.DirectorySeparatorChar,    '-')
            .Replace(Path.AltDirectorySeparatorChar, '-')
            .ToLowerInvariant();
    }

    /// <summary>
    /// Returns the per-project sessions directory under the global fuseraft home.
    /// All session artifact directories for a project live here.
    /// </summary>
    public static string GlobalProjectSessions(string slug) => Path.Combine(GlobalRoot, "sessions", slug);

    /// <summary>
    /// Expands <c>{session_id}</c> in a path. When the path also contains
    /// <c>{project_slug}</c> (runtime-artifact templates), the token is resolved
    /// from <see cref="Directory.GetCurrentDirectory"/> automatically so callers
    /// that only know the session ID continue to work without change.
    /// Also expands a leading <c>~</c> to the user home directory.
    /// </summary>
    public static string ExpandSessionId(string path, string sessionId)
    {
        var result = path.Replace("{session_id}", sessionId, StringComparison.Ordinal);
        if (result.Contains("{project_slug}"))
            result = result.Replace("{project_slug}", ProjectSlug(Directory.GetCurrentDirectory()), StringComparison.Ordinal);
        return result.StartsWith("~/") || result == "~" ? ExpandPath(result) : result;
    }

    /// <summary>
    /// Expands <c>{session_id}</c>, <c>{project_slug}</c>, and a leading <c>~</c> in a path.
    /// Use this for any path that may contain either global-template token.
    /// </summary>
    public static string ExpandSessionPaths(string path, string sessionId, string projectSlug) =>
        ExpandPath(
            path.Replace("{session_id}",   sessionId,   StringComparison.Ordinal)
                .Replace("{project_slug}", projectSlug, StringComparison.Ordinal));

    /// <summary>
    /// Replaces <c>{session_id}</c>, <c>{project_slug}</c>, and <c>~/</c> tokens inside
    /// arbitrary text (e.g. agent Instructions). Unlike <see cref="ExpandSessionPaths"/>,
    /// this does <em>not</em> call <c>Path.GetFullPath</c>, which would prepend the CWD to
    /// the entire multi-line string and corrupt it.
    /// </summary>
    public static string ExpandTextTokens(string text, string sessionId, string projectSlug)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return text
            .Replace("{session_id}",   sessionId,   StringComparison.Ordinal)
            .Replace("{project_slug}", projectSlug, StringComparison.Ordinal)
            .Replace("~/.fuseraft/",   GlobalRoot + "/", StringComparison.Ordinal)
            .Replace("~/",             home + "/",  StringComparison.Ordinal);
    }

    /// <summary>
    /// Expands <c>{project_slug}</c> and a leading <c>~</c> in a path.
    /// Use for project-scoped runtime paths that have no <c>{session_id}</c> token.
    /// </summary>
    public static string ExpandProjectPaths(string path, string projectSlug) =>
        ExpandPath(path.Replace("{project_slug}", projectSlug, StringComparison.Ordinal));

    // docs/ — agent-written markdown documents (research, reports, drafts, notes)
    public const string LocalDocs = ".fuseraft/docs";

    // templates/ — project `fuseraft init` templates, shared with the repo; they shadow user and built-in ones.
    public const string LocalTemplates = ".fuseraft/templates";

    // knowledge/objectives/ — long-horizon objectives, user-authored and local.
    public const string LocalObjectives         = ".fuseraft/knowledge/objectives";

    // checkpoints/ — session checkpoint files written when Checkpoint.Mode is set
    public const string LocalCheckpoints = ".fuseraft/checkpoints";

    // tests/ — tester-created test scripts and fixture files (any language/format)
    public const string LocalTests        = ".fuseraft/tests";
    public const string LocalTestFixtures = ".fuseraft/tests/fixtures";

    // Already-subdirectorized paths (unchanged locations)
    public const string LocalContext   = ".fuseraft/context";

    /// <summary>
    /// Returns a compact orientation block that tells agents exactly what is in the
    /// local <c>.fuseraft/</c> directory so they never need to scan it with
    /// <c>list_files</c> or <c>read_file</c> to discover its layout.
    /// Inject this into every agent system prompt at session start.
    /// </summary>
    /// <param name="includeLogs">
    /// When <c>false</c>, omits the <c>logs/</c> entries. Pass <c>false</c> in REPL mode
    /// where the session block in the system prompt already lists the log paths and
    /// directs the agent to use the <c>repl_session_*</c> tools for log access.
    /// </param>
    /// <summary>
    /// Returns a runtime environment block injected into every agent system prompt so agents
    /// know the OS, architecture, shell, working directory, and current date/time without
    /// having to infer or probe for them.
    /// </summary>
    public static string BuildOsEnvironmentBlock(bool includeDateTime = true)
    {
        string os, shell;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            os    = "Windows";
            shell = (Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe") +
                    " — for PowerShell, pass shell=\"powershell\" to shell_run/shell_run_script/shell_run_background " +
                    "and write the command as PowerShell, with no powershell -Command wrapper or cmd.exe escaping";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            os    = "macOS";
            shell = Environment.GetEnvironmentVariable("SHELL") ?? "zsh";
        }
        else
        {
            os    = "Linux";
            shell = Environment.GetEnvironmentVariable("SHELL") ?? "bash";
        }

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64   => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.X86   => "x86",
            Architecture.Arm   => "arm",
            _                  => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };

        var cwd = Directory.GetCurrentDirectory();

        var block = new System.Text.StringBuilder()
            .AppendLine("## Runtime Environment")
            .AppendLine($"OS: {os}")
            .AppendLine($"Architecture: {arch}")
            .AppendLine($"Shell: {shell}")
            .Append(    $"Working directory: {cwd}");
        if (includeDateTime)
            block.AppendLine().Append(DateTimeLine());
        return block.ToString();
    }

    /// <summary>The current local date and time, as the environment block states it.</summary>
    public static string DateTimeLine() =>
        $"Date/time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} ({TimeZoneInfo.Local.Id})";

    /// <param name="includeInfrastructure">
    /// When true (default), includes paths for orchestration-only artifacts: intent records,
    /// evidence graph, file version counters, briefs, test report, and conventions.
    /// Pass false in REPL sessions where these orchestration artifacts do not exist.
    /// </param>
    /// <param name="pluginArtifacts">
    /// Resolved artifact paths for the plugins actually loaded in this context.
    /// When non-null, only these entries are shown for the plugin-backed paths; when null
    /// and <paramref name="includeInfrastructure"/> is true, the full hardcoded list is used
    /// as a fallback so existing callers that have not adopted per-agent filtering still work.
    /// </param>
    /// <param name="onlyExistingProjectFiles">
    /// When true, the project-file section lists only the folders that exist. A REPL works in
    /// whatever project it is started in, and a listed folder reads as a fact about that project:
    /// told that tests live in <c>.fuseraft/tests/</c>, a model goes looking there for the
    /// project's tests. Orchestration agents leave it false, since they are told to create these.
    /// </param>
    public static string BuildFolderOrientationBlock(
        string sessionId,
        bool includeLogs = true,
        bool includeInfrastructure = true,
        IEnumerable<(string Path, string Label)>? pluginArtifacts = null,
        bool onlyExistingProjectFiles = false)
    {
        var slug = ProjectSlug(Directory.GetCurrentDirectory());

        string Expand(string template) => ExpandSessionPaths(template, sessionId, slug);
        string ExpandP(string template) => ExpandProjectPaths(template, slug);

        var sb = new System.Text.StringBuilder();

        // Collect artifact entries first; only emit the header if there is something to list.
        var artifacts = new System.Text.StringBuilder();
        if (includeLogs)
        {
            artifacts.AppendLine($"  {Expand(LocalEventsLog),-70} — team run event log (JSONL)");
            artifacts.AppendLine($"  {Expand(LocalReplEventsLog),-70} — REPL event log for this session (JSONL)");
            artifacts.AppendLine($"  {ExpandP(LocalAppLog),-70} — application log");
        }

        // Orchestration-only infrastructure paths — always shown for orchestrator agents.
        if (includeInfrastructure)
        {
            artifacts.AppendLine($"  {Expand(LocalIntents),-70} — in-progress intent records (consult before repeating work)");
            artifacts.AppendLine($"  {ExpandP(LocalEvidence),-70} — structured evidence graph");
            artifacts.AppendLine($"  {ExpandP(LocalFileVersions),-70} — per-file versioned write counters");
            artifacts.AppendLine($"  {Expand(LocalBrief),-70} — task brief (if present)");
            artifacts.AppendLine($"  {Expand(LocalBrownfieldBrief),-70} — brownfield discovery brief (if present)");
            artifacts.AppendLine($"  {LocalTestReport,-70} — tester output / validator input (if present)");
            artifacts.AppendLine($"  {Expand(LocalConventions),-70} — brownfield convention profile (if present)");
        }

        // Plugin artifact paths: per-agent collection when available, otherwise hardcoded fallback.
        if (pluginArtifacts is not null)
        {
            foreach (var (path, label) in pluginArtifacts)
                artifacts.AppendLine($"  {path,-70} — {label}");
        }
        else if (includeInfrastructure)
        {
            artifacts.AppendLine($"  {ExpandP(LocalChanges),-70} — tool-call change log");
            artifacts.AppendLine($"  {Expand(LocalSessionContext),-70} — shared handoff notes (read at turn start; write before handoff)");
            artifacts.AppendLine($"  {Expand(LocalChatroom),-70} — cross-agent chatroom messages (if present)");
            artifacts.AppendLine($"  {Expand(LocalSessionScratchpad),-70} — agent scratchpad files (session-scoped)");
        }

        if (artifacts.Length > 0)
        {
            sb.AppendLine("## Runtime artifacts — all stored globally under ~/.fuseraft/ (do not scan)");
            sb.AppendLine("Reference these paths directly when needed:");
            sb.Append(artifacts);
        }

        (string Path, string Line)[] projectFiles =
        [
            (".fuseraft/config",              "  .fuseraft/config/               — team files (fuseraft run)"),
            (".fuseraft/skills",              "  .fuseraft/skills/               — this project's skills"),
            (".fuseraft/bots",                "  .fuseraft/bots/                 — this project's bots"),
            (".fuseraft/evals",               "  .fuseraft/evals/                — eval suites (fuseraft eval)"),
            (".fuseraft/docs",                "  .fuseraft/docs/                 — write all markdown notes, reports, and drafts here"),
            (".fuseraft/tests",               "  .fuseraft/tests/                — write all test scripts and test support files here"),
            (".fuseraft/tests/fixtures",      "  .fuseraft/tests/fixtures/       — seed data, stubs, and fixture files"),
            (".fuseraft/context",             "  .fuseraft/context/              — injected reference documents (see .fuseraft/context/index.json)"),
        ];
        var shown = onlyExistingProjectFiles
            ? projectFiles.Where(f => Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), f.Path))).ToArray()
            : projectFiles;
        if (shown.Length > 0)
        {
            sb.AppendLine("## User-authored project files — tracked by git (in .fuseraft/)");
            foreach (var (_, line) in shown)
                sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }
}
