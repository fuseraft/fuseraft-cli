using System.ComponentModel;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Display;
using fuseraft.Cli.Protocol;
using fuseraft.Cli.Telemetry;
using fuseraft.Cli.Tui;
using fuseraft.Core;
using fuseraft.Infrastructure.Context;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Core.Skills;
using fuseraft.Core.Subagents;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Hooks;

namespace fuseraft.Cli.Commands.Repl;

public class ReplSettings : CommandSettings
{
    [CommandOption("-m|--model <ID>")]
    [Description("Model to chat with (e.g. claude-sonnet-5-5, gpt-6.2-sol, grok-4.7), for this session. Add --save to make it the default.")]
    public string? Model { get; set; }

    [CommandOption("--endpoint <URL>")]
    [Description("Provider URL for this session (e.g. https://api.x.ai/v1, http://localhost:11434). Your settings stay as they are.")]
    public string? Endpoint { get; set; }

    [CommandOption("--provider <TYPE>")]
    [Description("Provider for this session: openai (any OpenAI-compatible API), anthropic, azure or ollama. Your settings stay as they are.")]
    public string? Provider { get; set; }

    [CommandOption("--save")]
    [Description("Save --model as your default model (in ~/.fuseraft/settings.json).")]
    public bool Save { get; set; }

    [CommandOption("-s|--system <PROMPT>")]
    [Description("Instructions for the model, for this session (a system prompt).")]
    public string? SystemPrompt { get; set; }

    [CommandOption("--no-banner")]
    [Description("Don't show the startup banner.")]
    public bool NoBanner { get; set; }

    [CommandOption("--no-tools")]
    [Description("Chat only: the model gets no tools (no files, shell, search or Git).")]
    public bool NoTools { get; set; }

    [CommandOption("--verbose")]
    [Description("Show debug logs.")]
    public bool Verbose { get; set; }

    [CommandOption("--worktree [NAME]")]
    [Description("Work in a git worktree of this repository on branch fuseraft/<name> (a new name each time without one), so this chat's edits stay apart from your checkout. Removed on exit when nothing changed; kept otherwise.")]
    public FlagValue<string>? Worktree { get; set; }

    [CommandOption("--resume [ID]")]
    [Description("Continue an earlier chat: the latest one in this folder, or the one with this ID (see fuseraft sessions).")]
    public FlagValue<string>? Resume { get; set; }

    [CommandOption("--plugins <LIST>")]
    [Description("Turn on extra tools, comma-separated: Extended, Documents, Http, Browser, Scratchpad, Changes, SessionContext, Chatroom.")]
    public string? Plugins { get; set; }

    // Program.cs pre-parses --vscode; it is declared so Spectre accepts it, and hidden because only the VS Code extension passes it.
    [CommandOption("--vscode", IsHidden = true)]
    [Description("Speak the JSON bridge over stdio, for the VS Code extension.")]
    public bool VsCode { get; set; }

    [CommandOption("--yolo")]
    [Description("Turn off the safety checks: no approval prompts, and files, shell and Git aren't confined to this folder. Only for work you trust.")]
    public bool Yolo { get; set; }

    [CommandOption("--sandbox <MODE>")]
    [Description("Where shell commands run: path (here, confined to this folder; the default), os (here, under the OS sandbox: bubblewrap or Seatbelt, writes only to this folder, no network) or container (in a podman or docker container with this folder mounted, no network).")]
    public string? Sandbox { get; set; }

    [CommandOption("--sandbox-network")]
    [Description("Give the shell container (or OS sandbox) a network, for package installs. Needs --sandbox container or os.")]
    public bool SandboxNetwork { get; set; }

    [CommandOption("--sandbox-image <IMAGE>")]
    [Description("Image for the shell container, instead of the project's dev container image or a general one. Needs --sandbox container.")]
    public string? SandboxImage { get; set; }

    [CommandOption("--plain")]
    [Description("Use the line-based REPL instead of the full-screen one. Piped input or output always gets it.")]
    public bool Plain { get; set; }

    [CommandOption("--bot <NAME>")]
    [Description("Run as one of this project's bots (.fuseraft/bots/<name>.md): its instructions, goal, notes and tools, resuming its session. fuseraft bot chat <name> does this for you.")]
    public string? Bot { get; set; }

    [CommandOption("--profile <NAME>")]
    [Description("What the chat is for: coding (the default) or work, for documents, spreadsheets, research and files. A resumed chat keeps its profile.")]
    public string? Profile { get; set; }

    [CommandOption("--include <DIR>")]
    [Description("Let the model use another folder besides this one. Repeat it for more folders.")]
    public string[]? Include { get; set; }

    /// <summary>Set by <c>fuseraft exec</c>: its one task, its approvals, and whether stdout streams the bridge's events.</summary>
    internal (ExecRun Run, ExecApprovalService Approvals, bool Stream)? Exec { get; set; }

    internal IReadOnlySet<string> EnabledPlugins =>
        Plugins is null
            ? (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(
                Plugins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
}

public sealed class ReplCommand(ILoggerFactory loggerFactory) : AsyncCommand<ReplSettings>
{
    // The bridge's handshake: the first event a client sees, and the one carrying the protocol version.
    internal static object ReadyEvent(string sessionId, string modelId, string? title, string? autoTitle, string? bot = null, string? profile = null) => new
    {
        type            = "ready",
        protocolVersion = WireProtocol.Version,
        sessionId,
        model           = modelId,
        title,
        autoTitle,
        bot,
        profile         = profile ?? ReplProfile.Coding,
        midTurnCommands = ReplCommands.MidTurnCommands,
        commands        = ReplCommands.HostCommands,
    };

    private static HashSet<string> CoreFileSystemTools    => ReplToolCatalog.CoreFileSystemTools;
    private static HashSet<string> CoreShellTools         => ReplToolCatalog.CoreShellTools;
    private static HashSet<string> CoreGitTools           => ReplToolCatalog.CoreGitTools;
    private static HashSet<string> CoreSessionTools       => ReplToolCatalog.CoreSessionTools;
    private static HashSet<string> SessionDiagnosticTools => ReplToolCatalog.SessionDiagnosticTools;

    private static readonly HashSet<string> ShellCommandTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell_run", "shell_run_script",
    };

    public override Task<int> ExecuteAsync(
        CommandContext context, ReplSettings settings, CancellationToken cancellationToken)
    {
        // JSON bridge mode: active when launched from the VS Code webview panel
        // (--vscode + stdin redirected from the extension's child process).
        bool jsonMode = OrchestratorConfigLoader.VsCodeMode && Console.IsInputRedirected;
        if (settings.Exec is { } exec)
            return RunAsync(settings, exec.Stream, null, cancellationToken);
        return !jsonMode && !settings.Plain && ReplTui.Supported
            ? ReplTui.RunAsync(tui => RunAsync(settings, jsonMode, tui, cancellationToken))
            : RunAsync(settings, jsonMode, null, cancellationToken);
    }

    // A keychain that doesn't answer (a locked keyring waiting on its unlock prompt) is reported, not a crash.
    internal static async Task<string?> TryLoadKeyAsync(IApiKeyStore keyStore, UserConfig cfg)
    {
        try
        {
            await KeyStorePersistence.LoadAsync(keyStore, cfg);
            return null;
        }
        catch (TimeoutException ex) { return ex.Message; }
    }

    private static int KeychainFailed(string message, bool jsonMode)
    {
        if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = message });
        else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(message)}[/]");
        return 1;
    }

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    /// <summary>
    /// The directory a resumed session should run in: <paramref name="savedCwd"/> when it differs
    /// from <paramref name="currentCwd"/> and still exists, otherwise null (stay put). The
    /// conversation is full of paths under the directory it ran in, and the sandbox is rooted at
    /// the current one, so resuming anywhere else gets the model's file and shell calls blocked.
    /// </summary>
    internal static string? ResumeDirectory(string? savedCwd, string currentCwd)
    {
        if (string.IsNullOrWhiteSpace(savedCwd)) return null;
        var saved   = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savedCwd));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentCwd));
        if (string.Equals(saved, current, PathComparison)) return null;
        return Directory.Exists(saved) ? saved : null;
    }

    /// <summary>
    /// The most recently updated session that ran in <paramref name="cwd"/>, or null when none
    /// did — what a bare <c>--resume</c> picks up. <paramref name="sessions"/> needn't be sorted.
    /// </summary>
    internal static ReplSessionSnapshot? LatestSessionIn(IEnumerable<ReplSessionSnapshot> sessions, string cwd)
    {
        var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        return sessions
            .Where(s => s.Bot is null && !string.IsNullOrWhiteSpace(s.Cwd) &&
                        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s.Cwd)), dir, PathComparison))
            .MaxBy(s => s.LastUpdatedAt);
    }

    private static void EnterSessionDirectory(string? savedCwd, bool jsonMode)
    {
        if (string.IsNullOrWhiteSpace(savedCwd)) return;
        var current = Directory.GetCurrentDirectory();
        if (ResumeDirectory(savedCwd, current) is { } target)
        {
            Directory.SetCurrentDirectory(target);
            if (!jsonMode)
                AnsiConsole.MarkupLine($"[dim]Resuming in [/][bold]{Markup.Escape(target)}[/][dim], where this session ran.[/]");
            return;
        }
        if (Directory.Exists(savedCwd)) return;

        var msg = $"This session ran in {savedCwd}, which no longer exists — resuming in {current}. " +
                  "Paths from the session may be outside the sandbox.";
        if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = msg });
        else          AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(msg)}[/]");
    }

    // The VS Code and web panels read only the bridge's events, so a plain-text error left them showing nothing.
    internal static int ResumeFailed(string message, bool jsonMode)
    {
        if (jsonMode)
        {
            ReplJsonBridge.Emit(new { type = "error", text = message });
            return 1;
        }
        AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(message)}[/]");
        AnsiConsole.MarkupLine("[dim]  Use /sessions inside the REPL to list resumable sessions.[/]");
        return 1;
    }

    private async Task<int> RunAsync(
        ReplSettings settings, bool jsonMode, ReplTui? tui, CancellationToken cancellationToken)
    {
        // Load snapshot when --resume is specified — first, because a session resumed from
        // another directory moves back into the one it ran in before anything below reads the
        // current directory (the sandbox root, approvals, project instructions, memories).
        ReplWorktrees.Worktree? chatTree = null;
        if (settings.Worktree is { IsSet: true } worktreeFlag)
        {
            var name = string.IsNullOrWhiteSpace(worktreeFlag.Value) ? $"chat-{DateTime.Now:yyyyMMdd-HHmmss}" : worktreeFlag.Value.Trim();
            string? treeError = settings.Resume is { IsSet: true } ? "--worktree and --resume can't be used together: resume the chat from inside its worktree." : null;
            chatTree = treeError is null ? ReplWorktrees.Ensure(Directory.GetCurrentDirectory(), name, out treeError) : null;
            if (chatTree is null)
            {
                if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = treeError });
                else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(treeError ?? "Couldn't create the worktree.")}[/]");
                return 2;
            }
            Directory.SetCurrentDirectory(ReplWorktrees.Mirror(chatTree, Directory.GetCurrentDirectory()));
            var where = $"Working in a worktree on branch {chatTree.Branch}: {chatTree.Path}";
            if (jsonMode) ReplJsonBridge.Emit(new { type = "info", text = where });
            else AnsiConsole.MarkupLine($"[dim]{Markup.Escape(where)}[/]");
        }

        ReplSessionSnapshot? snapshot = null;
        if (settings.Resume is { IsSet: true } resume)
        {
            var resumeId = resume.Value?.Trim();
            if (string.IsNullOrEmpty(resumeId))
            {
                snapshot = LatestSessionIn(await ReplSessionSnapshot.ListAsync(), Directory.GetCurrentDirectory());
                if (snapshot is null)
                    return ResumeFailed("No saved session found for this directory.", jsonMode);
            }
            else
            {
                snapshot = await ReplSessionSnapshot.LoadAsync(resumeId);
                if (snapshot is null)
                    return ResumeFailed($"No saved session found with ID '{resumeId}'.", jsonMode);
            }
            if (snapshot.Bot is { } owner && !string.Equals(owner, settings.Bot?.Trim(), StringComparison.Ordinal))
            {
                var msg = $"Session {snapshot.SessionId} is the bot {owner}'s conversation. Talk to it with fuseraft bot chat {owner}.";
                if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = msg });
                else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(msg)}[/]");
                return 1;
            }
            EnterSessionDirectory(snapshot.Cwd, jsonMode);
        }

        // A resumed chat keeps the profile it started with unless --profile names another.
        if (!ReplProfile.TryParse(settings.Profile, out var flagProfile) || (settings.Profile is not null && !string.IsNullOrWhiteSpace(settings.Bot)))
        {
            var msg = settings.Bot is not null && ReplProfile.TryParse(settings.Profile, out _)
                ? "--profile can't be combined with --bot: a bot's file sets its instructions and tools."
                : $"Unknown profile '{settings.Profile}'. Use one of: {string.Join(", ", ReplProfile.Names)}.";
            if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = msg });
            else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(msg)}[/]");
            return 1;
        }
        var profile = settings.Profile is not null ? flagProfile : snapshot?.Profile;

        ReplBotMode? botMode = null;
        using var botLock = new ReplBotMode.LockHolder();
        if (!string.IsNullOrWhiteSpace(settings.Bot))
        {
            botMode = ReplBotMode.Load(settings.Bot.Trim(), Directory.GetCurrentDirectory(), out var botError);
            if (botMode is null)
            {
                if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = botError });
                else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(botError ?? "Could not load the bot.")}[/]");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(settings.Model) && botMode.Bot.Model is { } botModel)
                settings.Model = botModel;
            botLock.Held = botMode.TryLockForChat(out var busy);
            if (botLock.Held is null)
            {
                var msg = $"{botMode.Bot.Name} is busy ({busy}). Try again when it's done.";
                if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = msg });
                else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(msg)}[/]");
                return 1;
            }
        }

        var keyStore = ApiKeyStoreFactory.Create();
        var (userCfg, legacyKey) = UserConfigStore.Load();
        FileLedger.Shared.TrackedFiles = userCfg?.Files?.TrackedFiles ?? FilesConfig.DefaultTrackedFiles;

        if (OrchestratorConfigLoader.VsCodeMode)
        {
            // A host that names the model (fuseraft-web, per account) needs no config file: --model plus
            // FUSERAFT_API_KEY is a complete setup. Nothing here is saved unless --save asks.
            userCfg = WithHostModel(userCfg, settings.Model, settings.Provider, settings.Endpoint);

            // Running from VS Code. Prefer an API key explicitly injected by the
            // extension (FUSERAFT_API_KEY), then fall back to any legacy plaintext
            // key still in the config file, then to the OS keychain.  The env-var
            // path exists for future use; most users will hit the keychain fallback.
            // An injected key goes wherever the host points this run, so it isn't scoped.
            if (userCfg is not null)
            {
                var envKey = Environment.GetEnvironmentVariable("FUSERAFT_API_KEY");
                if (!string.IsNullOrEmpty(envKey))
                    userCfg.ApiKey = envKey;
                else if (!string.IsNullOrEmpty(legacyKey))
                {
                    userCfg.ApiKey       = legacyKey;
                    userCfg.ApiKeyOrigin = ProviderKeys.Origin(KeyStorePersistence.EndpointOf(userCfg));
                }
                else if (await TryLoadKeyAsync(keyStore, userCfg) is { } keyError)
                    return KeychainFailed(keyError, jsonMode);
            }
        }
        else if (!string.IsNullOrEmpty(legacyKey))
        {
            userCfg ??= new UserConfig();
            userCfg.ApiKey = legacyKey;
            if (await KeyStorePersistence.TryStoreAsync(keyStore, userCfg, legacyKey))
                AnsiConsole.MarkupLine($"[dim]API key migrated to {Markup.Escape(keyStore.StoreName)}.[/]");
            UserConfigStore.Save(userCfg);
        }
        else if (userCfg is not null && await TryLoadKeyAsync(keyStore, userCfg) is { } keyError)
        {
            return KeychainFailed(keyError, jsonMode);
        }

        if ((userCfg is null || !userCfg.IsConfigured)
            && fuseraft.Cli.EnvironmentKey.Adopt(userCfg, settings.Model, Environment.GetEnvironmentVariable) is { } fromEnv)
        {
            userCfg = fromEnv.Config;
            if (!jsonMode)
                AnsiConsole.MarkupLine($"[dim]Using {fromEnv.EnvVar} from your environment with {Markup.Escape(userCfg.ModelId)}. " +
                                       "/provider setup saves a provider and key instead.[/]");
        }

        var modelId = ResolveModelId(settings, userCfg);

        bool pendingSave = false;
        bool keyStored   = true;
        if (userCfg == null || !userCfg.IsConfigured)
        {
            var reason = SetupReason.Describe(userCfg, UserConfigStore.ConfigPath, keyStore.IsAvailable ? keyStore.StoreName : null);
            if (jsonMode)
            {
                ReplJsonBridge.Emit(new { type = "error", text = $"fuseraft is not configured. {reason} {HostSetupHint}" });
                return 1;
            }
            if (Console.IsInputRedirected || settings.Exec is not null)
            {
                AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(reason)}");
                AnsiConsole.MarkupLine($"[dim]{Markup.Escape(SetupReason.Fix(userCfg, UserConfigStore.ConfigPath, keyStore.IsAvailable))}[/]");
                return 1;
            }
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(reason)}[/]");
            AnsiConsole.WriteLine();
            string? wizardKey;
            bool selectedFromList;
            (userCfg, wizardKey, selectedFromList) = await ReplFactory.RunSetupWizardAsync(modelId, userCfg);
            if (userCfg is null || wizardKey is null) return 1;
            keyStored = string.IsNullOrEmpty(wizardKey) || await KeyStorePersistence.TryStoreAsync(keyStore, userCfg, wizardKey);
            userCfg.ApiKey = wizardKey;
            modelId        = userCfg.ModelId;
            if (selectedFromList)
            {
                UserConfigStore.Save(userCfg);
                AnsiConsole.MarkupLine($"[dim]Settings saved to[/] [bold]{Markup.Escape(UserConfigStore.ConfigPath)}[/]");
                if (keyStored)
                    AnsiConsole.MarkupLine($"[dim]API key stored in[/] [bold]{Markup.Escape(keyStore.StoreName)}[/]");
            }
            else
            {
                pendingSave = true;
            }
        }

        // A project's settings: at a terminal, the ones waiting for approval are shown once, to use or not; elsewhere
        // they're a warning. --model, and a bot's own model, beat a project's.
        var projectDir = Directory.GetCurrentDirectory();
        var project    = ProjectSettings.Session(projectDir);
        if (project.Pending is { } pending && !jsonMode && !Console.IsInputRedirected && settings.Exec is null && SettingsTrustCommand.Confirm(pending, ReplInput.Confirm))
        {
            ProjectApprovals.Approve(projectDir, pending);
            project = ProjectSettings.Session(projectDir);
        }
        foreach (var warning in project.Warnings)
        {
            if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = warning });
            else AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(warning)}");
        }
        if (string.IsNullOrWhiteSpace(settings.Model) && project.ModelId is { } projectModel)
            modelId = projectModel;

        if (string.IsNullOrEmpty(modelId))
        {
            if (jsonMode)
                ReplJsonBridge.Emit(new { type = "error", text = $"No model specified and no supported API key found. {HostSetupHint}" });
            else
            {
                AnsiConsole.MarkupLine("[red]✗ No model specified and no supported API key found.[/]");
                AnsiConsole.MarkupLine("[dim]Run[/] [bold]fuseraft repl[/] [dim]to configure, or pass[/] [bold]--model[/].");
            }
            return 1;
        }

        if (settings.Save && !string.IsNullOrEmpty(settings.Model))
        {
            userCfg.ModelId = modelId;
            UserConfigStore.Save(userCfg);
            if (jsonMode)
                ReplJsonBridge.Emit(new { type = "info", text = $"Saved default model: {modelId}" });
            else
                AnsiConsole.MarkupLine($"[dim]Saved[/] [bold]{Markup.Escape(modelId)}[/] [dim]as default model in[/] [bold]{Markup.Escape(UserConfigStore.ConfigPath)}[/]");
        }

        var connection  = ConnectionOverride.From(settings.Provider, settings.Endpoint);
        var modelConfig = ReplFactory.BuildModelConfig(modelId, userCfg, connection: connection);
        if (connection is null && userCfg is not null && ReplFactory.MovesVendor(userCfg, modelId)
            && ChatClientFactory.EndpointFor(modelId, string.Empty, string.Empty) is var vendorEndpoint)
        {
            try
            {
                if (await ProviderKeys.RetrieveAsync(keyStore, vendorEndpoint) is { } vendorKey)
                    modelConfig = modelConfig with { ApiKey = vendorKey, ApiKeyOrigin = ProviderKeys.Origin(vendorEndpoint) };
            }
            catch (KeyStoreUnavailableException) { }
        }
        var sessionHeaders = ModelHeaders.ForSession(userCfg, project);
        var transport = TransportOptions.From(userCfg).WithSessionHeaders(userCfg, sessionHeaders);
        foreach (var warning in sessionHeaders.Warnings)
        {
            if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = warning });
            else AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(warning)}");
        }
        using var factory = new ChatClientFactory(transport: transport);
        fuseraft.Infrastructure.Storage.ModelLimitStore.Enable(factory);

        // Persisted REPL defaults (UserConfig.Repl) can only add to what the CLI flags for
        // this invocation already request, never take something away — e.g. a configured
        // `noBanner: true` can't be un-set from the command line, matching how --plugins
        // and --no-banner behave everywhere else (flags enable, they don't disable a default).
        // A project's approved repl.plugins start on like --plugins.
        var startPlugins   = new HashSet<string>(settings.EnabledPlugins.Concat(project.Plugins).Concat(ReplProfile.Plugins(profile)), StringComparer.OrdinalIgnoreCase);
        var enabledPlugins = new HashSet<string>(startPlugins, StringComparer.OrdinalIgnoreCase);
        if (userCfg?.Repl?.Plugins is { Count: > 0 } cfgPlugins)
            enabledPlugins.UnionWith(cfgPlugins);
        bool noBanner = settings.NoBanner || settings.Exec is not null || (userCfg?.Repl?.NoBanner ?? false);
        bool verbose  = settings.Verbose  || (userCfg?.Repl?.Verbose  ?? false);
        // A bot can run with nobody watching, so only an explicit --yolo opens it up, never the saved setting.
        bool yolo     = settings.Yolo     || (botMode is null && (userCfg?.Repl?.Yolo ?? false));

        var toolsByCategory = new Dictionary<string, List<AIFunction>>(StringComparer.OrdinalIgnoreCase);

        // HITL (human-in-the-loop) mode — on by default (safe-by-default), toggled at runtime
        // via /hitl, or skipped entirely with --yolo for trusted/unattended sessions. Reuses the
        // same IHumanApprovalService.PromptShellCommandAsync/PromptToolActionAsync y/N gates
        // `fuseraft run --hitl` wires into ShellPlugin/FileSystemPlugin/GitPlugin/HttpPlugin
        // (OrchestratorBuilder.ResolveSecurityConfig), just made toggleable mid-session: the
        // closures below are each plugin's only construction opportunity, so they read hitlState
        // live on every call rather than a fixed flag baked in at startup. In jsonMode (VS Code
        // webview), the console-based prompt would write to stdout the extension can't parse and
        // block on a stdin reply it can never send — use the JSON-bridge approval service
        // instead so the webview can render and answer it.
        var hitlState = new HitlModeState
        {
            Enabled             = !yolo,
            // exec refuses what its --approve doesn't cover, so a provably read-only command must not count as one.
            AutoApproveReadOnly = settings.Exec is not null || (userCfg?.Repl?.HitlAutoApproveReadOnly ?? false),
        };

        // Sandbox root for FileSystem/Shell/Git — confines those plugins' filesystem/repo access
        // to the launch directory by default, same as --yolo skips HITL. null (via --yolo) means
        // fully unconstrained, matching pre-safety-default behavior.
        string? sandboxRoot = yolo ? null : Directory.GetCurrentDirectory();

        // A project can ask for the container; only an explicit --sandbox overrides it.
        var sandboxMode = (settings.Sandbox ?? project.Sandbox ?? userCfg?.Repl?.Sandbox ?? "path").Trim().ToLowerInvariant();
        var fromProject = settings.Sandbox is null && project.Sandbox is not null;
        string? sandboxError =
            sandboxMode is not ("path" or "container" or "os") ? $"--sandbox must be path, os or container, not '{settings.Sandbox ?? userCfg?.Repl?.Sandbox}'."
            : fromProject && OperatingSystem.IsWindows() ? $"{ProjectSettings.FileName} asks for repl.sandbox container, which runs on Linux and macOS. Run fuseraft inside WSL, or pass --sandbox path to run without it."
            : sandboxMode == "path" && (settings.SandboxNetwork || settings.SandboxImage is not null) ? "--sandbox-network and --sandbox-image need --sandbox container (or os, for --sandbox-network)."
            : sandboxMode == "os" && settings.SandboxImage is not null ? "--sandbox-image needs --sandbox container."
            : sandboxMode == "os" && !settings.NoTools && OsSandbox.Unavailable() is { } osMissing ? osMissing
            : sandboxMode == "container" && OperatingSystem.IsWindows() ? "--sandbox container runs on Linux and macOS. On Windows, run fuseraft inside WSL."
            : null;
        if (sandboxError is not null)
        {
            if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = sandboxError });
            else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(sandboxError)}[/]");
            return 1;
        }
        bool containerShell = sandboxMode == "container" && !settings.NoTools;

        if (!jsonMode && yolo)
            AnsiConsole.MarkupLine(
                $"[yellow]⚠ {(settings.Yolo ? "--yolo" : "yolo (repl.yolo setting)")}:[/] [dim]no /hitl approval prompts, no filesystem{(containerShell ? "/git sandbox (shell commands still run in the container)" : "/shell/git sandbox")} — full unattended access enabled.[/]");

        // --include: additional allowed roots layered on top of sandboxRoot, shared by reference
        // with every sandboxed plugin (see IncludedRootsState) so a HITL-approved sandbox-escape
        // grant made through any one tool is immediately honored by the rest. Meaningless under
        // --yolo (already fully unsandboxed) — warn rather than silently drop the flag.
        //
        // allowEscapeGrants is false whenever the approval service resolving this session's
        // prompts is NonInteractiveHumanApprovalService (piped stdin, not the VS Code JSON
        // bridge — see the approvalService assignment below, which this must stay in sync with).
        // That service answers every ordinary HITL prompt permissively so a script doesn't hang
        // — reasonable for "let this one shell command run" — but a sandbox-escape grant is a
        // silent, PERMANENT widening of the sandbox boundary for the rest of the session, not
        // one more disposable answer to one more prompt. Without this, hardening piped/served
        // REPL sessions against hanging/corrupting stdin would otherwise make the sandbox
        // boundary itself a standing no-op for those same sessions on the very first denial.
        var includedRoots = new IncludedRootsState(allowEscapeGrants: settings.Exec is null && (jsonMode || !Console.IsInputRedirected));
        if (settings.Include is { Length: > 0 } rawIncludes)
        {
            if (yolo)
            {
                if (!jsonMode)
                    AnsiConsole.MarkupLine("[yellow]⚠ --include is ignored under --yolo[/] [dim](no sandbox is active).[/]");
            }
            else
            {
                var includeComparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var raw in rawIncludes)
                {
                    var expanded = FuseraftPaths.ExpandPath(raw);
                    if (!Directory.Exists(expanded))
                    {
                        var msg = $"--include directory not found: {expanded}";
                        if (jsonMode) ReplJsonBridge.Emit(new { type = "error", text = msg });
                        else AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(msg)}[/]");
                        return 1;
                    }
                    // Skip a root already covered by the primary sandbox root — redundant, and
                    // would otherwise add noise to the banner/system-prompt roots list.
                    var sandboxPrefix = sandboxRoot!.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    var expandedCheck = expanded.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (expandedCheck.StartsWith(sandboxPrefix, includeComparison))
                        continue;
                    includedRoots.TryAdd(expanded);
                }
            }
        }

        // ctxForStdin is assigned once `ctx` exists below — captured by reference so the pump's
        // cancel callback always reaches the live session, even though the pump itself (and the
        // approval service that shares it) must be constructed before `ctx` is.
        ReplSessionContext? ctxForStdin = null;
        ReplStdinPump? stdinPump = jsonMode
            ? new ReplStdinPump(settings.Exec is null ? Console.In : TextReader.Null, () => ctxForStdin?.ActiveCts)
            : null;
        // Piped stdin with no --vscode bridge (jsonMode false) still hits ConsoleHumanApprovalService's
        // blocking Console.ReadLine() otherwise: it either desyncs the session (a prompt's reply is
        // read from what was meant to be the next piped REPL turn) or hangs outright. Fall back to the
        // same non-interactive, permissive approval service EvalCommand uses for its own no-TTY case.
        IHumanApprovalService approvalService = settings.Exec is { } execRun
            ? execRun.Approvals
            : jsonMode
            ? new JsonBridgeHumanApprovalService(stdinPump!,
                questions: Environment.GetEnvironmentVariable(JsonBridgeHumanApprovalService.QuestionsEnvVar) == "1")
            : Console.IsInputRedirected
                ? new NonInteractiveHumanApprovalService()
                : new ConsoleHumanApprovalService();
        var nonInteractive = approvalService is NonInteractiveHumanApprovalService or ExecApprovalService;
        var hookedApproval = new HookedApprovalService(approvalService);
        approvalService = hookedApproval;
        // Loaded once and reused below for both ShellPlugin and FileSystemPlugin so a single
        // Security block in .fuseraft/config/orchestration.yaml governs both surfaces.
        // DefaultSecurityPolicy is merged in unconditionally (not just when that file exists)
        // so "don't leak secrets into context" holds even for a project with no security
        // config at all — the same baseline PluginRegistry.Configure applies for orchestration.
        var securityWarnings     = new List<string>();
        var security             = ReplSecurity.For(TryLoadDefaultSecurityConfig(), project, securityWarnings);
        var effectiveShellPolicy = security.ShellPolicy;
        var fsDenyPatterns       = security.FileSystemDeny;
        foreach (var warning in securityWarnings)
        {
            if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = warning });
            else AnsiConsole.MarkupLine($"[yellow]![/] {Markup.Escape(warning)}");
        }
        // "Always" and "never" answers (see ReplApprovals), starting from the ones saved for this directory, and the
        // approval policy, whose model is set once the session's is known.
        // A bot's approvals are its own: its allow list decides while nobody is watching, and the "always" and "never"
        // answers given in its chats are kept with it, not with the project a person works in.
        var approvalPolicy = new ReplApprovalPolicy { Setting = botMode is null ? project.ApprovalPolicy ?? userCfg?.Repl?.ApprovalPolicy : null };
        var approvals = new ReplApprovals(
            ReplApprovalStore.ForWorkspace(botMode?.Store.Root ?? Directory.GetCurrentDirectory()),
            Directory.GetCurrentDirectory(), approvalPolicy);
        // A "never" holds with HITL off too: it's the user's own rule, not a prompt.
        // Started now so an image pull is under way before the first command; the ShellPlugin owns and removes it.
        var osSandbox = sandboxMode == "os" && !settings.NoTools
            ? new OsSandbox(Directory.GetCurrentDirectory(), settings.SandboxNetwork || (userCfg?.Repl?.SandboxNetwork ?? false), () => includedRoots.Snapshot())
            : null;
        var shellContainer = containerShell
            ? new ContainerShell(Directory.GetCurrentDirectory(),
                new ShellContainerConfig
                {
                    Image   = settings.SandboxImage ?? userCfg?.Repl?.SandboxImage,
                    Network = settings.SandboxNetwork || (userCfg?.Repl?.SandboxNetwork ?? false),
                    Runtime = userCfg?.Repl?.SandboxRuntime,
                },
                () => includedRoots.Snapshot(),
                notice =>
                {
                    if (jsonMode) ReplJsonBridge.Emit(new { type = "info", text = notice });
                    else AnsiConsole.MarkupLine($"[dim]{Markup.Escape(notice)}[/]");
                })
            : null;
        shellContainer?.StartInBackground();

        // A bot's deny and built-in rules hold in its chats too, with a person there to approve. In a wake the waker
        // answers every approval itself, and logs what they refuse.
        var botChat = botMode is not null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ReplBotMode.RunIdEnvVar));
        bool BotRefuses(fuseraft.Core.Bots.BotApprovalRequest request)
        {
            if (!botChat || fuseraft.Core.Bots.BotPolicy.Refusal(botMode!.Bot, request) is not { } refused) return false;
            var text = $"{botMode.Bot.Name} may never {request.Describe()}: {refused.Rule}.";
            fuseraft.Core.Bots.BotAudit.Append(botMode.Store, new() { At = DateTimeOffset.UtcNow, Event = fuseraft.Core.Bots.BotAuditEvents.Refused,
                                                                     Where = "chat", Request = request, Rule = refused.Rule, By = fuseraft.Cli.Commands.Bot.BotCli.LocalUser });
            if (jsonMode) ReplJsonBridge.Emit(new { type = "info", text });
            else AnsiConsole.MarkupLine($"[yellow]⊘ {Markup.Escape(text)}[/]");
            return true;
        }
        // In a bot's chat, every call is logged with what the person there decided.
        async Task<bool> BotChat(fuseraft.Core.Bots.BotApprovalRequest request, Func<Task<bool>> decide)
        {
            if (BotRefuses(request)) return false;
            var ok = await decide();
            if (botChat)
                fuseraft.Core.Bots.BotAudit.Append(botMode!.Store, new()
                {
                    At      = DateTimeOffset.UtcNow,
                    Event   = ok ? fuseraft.Core.Bots.BotAuditEvents.Allowed : fuseraft.Core.Bots.BotAuditEvents.Denied,
                    Where   = "chat",
                    Request = request,
                    Rule    = hitlState.Enabled ? null : "approvals off in the chat",
                    By      = fuseraft.Cli.Commands.Bot.BotCli.LocalUser,
                });
            return ok;
        }

        using ShellPlugin? shellPlugin  = settings.NoTools ? null : new ShellPlugin(
            sandboxRoot:    sandboxRoot,
            shellPolicy:    effectiveShellPolicy,
            approveCommand: ApprovalScope.Guard(cmd => BotChat(new("shell_command", null, null, cmd), () => hitlState.RequiresShellApproval(cmd)
                ? approvals.ShellAsync(cmd, offer => approvalService.PromptShellCommandAsync(cmd, offer))
                : Task.FromResult(!approvals.ShellDenied(cmd)))),
            includedRoots:  includedRoots,
            blockCredentialFiles: security.DenyCredentialFiles,
            denyPatterns:   fsDenyPatterns,
            container:      shellContainer,
            environmentPolicy: ShellPolicyFrom(userCfg?.Shell),
            osSandbox:      osSandbox);

        // Same y/N gate as ShellPlugin's approveCommand above, generalized to the mutating
        // FileSystem/Git/Http tools — see IHumanApprovalService.PromptToolActionAsync.
        Func<string, Func<string, string, Task<bool>>> approveToolAction = pluginName =>
            ApprovalScope.Guard((action, detail) => BotChat(new("tool_action", pluginName, action, detail), () => hitlState.Enabled
                ? approvals.ToolActionAsync(pluginName, action, detail,
                    offer => approvalService.PromptToolActionAsync(pluginName, action, detail, offer))
                : Task.FromResult(!approvals.ToolDenied(pluginName, action, detail))));

        // Diff-aware counterpart to approveToolAction, used only by write_file/patch_file
        // (see IHumanApprovalService.PromptFileWriteAsync) so the approval prompt can render
        // the actual before/after content instead of just the resolved path.
        //
        // The full-screen REPL and the VS Code panel also note how many lines each write adds and removes, for the ✎ line
        // they show once the write has gone through (see ReplTurn) — this is the one place that sees both versions whether
        // HITL asks or not.
        var fileWriteStats = new System.Collections.Concurrent.ConcurrentDictionary<string, (int Added, int Removed)>(StringComparer.Ordinal);
        var fileWriteDiffs = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Old, string New)>(StringComparer.Ordinal);
        var bridgeDiffs    = jsonMode && Environment.GetEnvironmentVariable(ReplJsonBridge.DiffsEnvVar) == "1";
        Func<string, string, string, string, Task<bool>> approveFileWrite =
            ApprovalScope.Guard((action, path, oldContent, newContent) =>
            {
                if (tui is not null || jsonMode)
                {
                    var diff = UnifiedDiff.Build(oldContent, newContent);
                    fileWriteStats[Path.GetFullPath(path)] = (diff.Added, diff.Removed);
                    if (bridgeDiffs && oldContent.Length + newContent.Length <= ReplJsonBridge.MaxToolOutputChars)
                        fileWriteDiffs[Path.GetFullPath(path)] = (oldContent, newContent);
                }
                return BotChat(new("file_write", "FileSystem", action, path), () => hitlState.Enabled
                    ? approvals.FileWriteAsync(path,
                        offer => approvalService.PromptFileWriteAsync(action, path, oldContent, newContent, offer),
                        summary: $"{action} {path}\n{UnifiedDiff.Build(oldContent, newContent).Text}")
                    : Task.FromResult(true));
            });
        SubagentPlugin? subagent        = null;
        IReadOnlyList<string> agentProblems = [];
        IReadOnlyList<AgentSkill> discoveredSkills = [];
        string?         skillsCatalog   = null;
        ReplSkillLibrary? skillLibrary  = null;
        List<AIFunction>? explorerTools = null;
        List<AIFunction> sessionDiagnosticTools = [];
        TodoPlugin?     todoPlugin      = null;
        FileSystemPlugin? fsPluginForCategory = null;
        McpSessionManager? mcpManager          = null;
        fuseraft.Infrastructure.Lsp.LspManager? lspManager = null;
        BrowserPlugin? browserPlugin = null;
        var cwd              = Directory.GetCurrentDirectory();
        var sessionId        = snapshot?.SessionId ?? StringHelpers.NewSessionId();
        var extensions = fuseraft.Core.Extensions.ExtensionStore.Enabled();
        foreach (var unapproved in extensions.Where(e => !e.RunnablesApproved && fuseraft.Core.Extensions.ExtensionStore.RunnablesHash(e.Directory).Length > 0))
        {
            var msg = $"Extension {unapproved.Name}'s MCP servers and hooks are off until you approve them: fuseraft extensions approve {unapproved.Name}.";
            if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = msg });
            else AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(msg)}[/]");
        }
        var extensionHooks = extensions.Where(e => e.RunnablesApproved)
            .Select(e => fuseraft.Core.Extensions.ExtensionStore.Hooks(e.Directory, out _)).OfType<HooksConfig>().ToList();
        var hooks = ReplHooks.From(fuseraft.Core.Extensions.ExtensionStore.MergeHooks(userCfg?.Hooks, extensionHooks), cwd, sessionId, text =>
        {
            if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text });
            else AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(text)}[/]");
        });
        hookedApproval.Hooks = hooks;
        var toolArtifactsDir = Path.Combine(cwd, FuseraftPaths.ExpandSessionId(FuseraftPaths.LocalSessionToolArtifacts, sessionId));
        List<AIFunction>? fsFunctions    = null;
        List<AIFunction>? shellFunctions = null;
        List<AIFunction>? gitFunctions   = null;
        if (!settings.NoTools)
        {
            // The session's offloaded tool results (see ToolResultArtifactStore) live outside the workspace, and
            // the stub that replaces one sends the model to read it with these tools.
            fsPluginForCategory = new FileSystemPlugin(sandboxRoot: sandboxRoot, approveAction: approveToolAction("FileSystem"), approveWrite: approveFileWrite, includedRoots: includedRoots, denyPatterns: fsDenyPatterns,
                exemptedPaths: [toolArtifactsDir], ledger: FileLedger.Shared);
            fsFunctions    = PluginRegistry.GetFunctionsFromObject(fsPluginForCategory)
                .Concat(PluginRegistry.GetFunctionsFromObject(new FileSystemManagementOps(fsPluginForCategory, sandboxRoot: sandboxRoot, includedRoots: includedRoots, exemptedPaths: [toolArtifactsDir])))
                .ToList();
            // Explorations can run side by side, and each may run commands.
            shellFunctions = ToolConcurrency.OneAtATime(PluginRegistry.GetFunctionsFromObject(shellPlugin!), ShellCommandTools);
            gitFunctions   = PluginRegistry.GetFunctionsFromObject(new GitPlugin(approveToolAction("Git"), sandboxRoot, includedRoots, fsDenyPatterns)).ToList();
            toolsByCategory["Search"]     = PluginRegistry.GetFunctionsFromObject(new SearchPlugin(sandboxRoot, includedRoots, fsDenyPatterns)).ToList();
            todoPlugin                    = new TodoPlugin();
            toolsByCategory["Todo"]       = PluginRegistry.GetFunctionsFromObject(todoPlugin).ToList();
            if (approvalService.CanAskQuestions)
                toolsByCategory["Ask"]    = PluginRegistry.GetFunctionsFromObject(new AskPlugin(approvalService)).ToList();
            // A settings change outlasts the chat, and some loosen a protection: the user approves each one, even with approvals
            // off. The non-interactive service would approve it unseen, so there the tools aren't offered.
            if (!nonInteractive)
                toolsByCategory["Settings"] = PluginRegistry.GetFunctionsFromObject(new SettingsPlugin(
                    ApprovalScope.Guard(detail => BotChat(new("tool_action", "Settings", "settings_set", detail), async () =>
                        await approvalService.PromptToolActionAsync("Settings", "settings_set", detail, ApprovalOffer.None)
                            is ApprovalAnswer.Yes or ApprovalAnswer.Always)),
                    changes =>
                    {
                        if (ctxForStdin?.UserCfg is not { } live) return;
                        foreach (var (key, value) in changes) SettingsSetCommand.Apply(live, key, value);
                    },
                    ProjectSettings.IsGlobalFile(cwd) ? null : cwd,
                    async keys => ctxForStdin is { } live
                        ? await ReplProjectLive.ApplyAsync(live, cwd, settings.Yolo, keys)
                        : new HashSet<string>(),
                    async server => ctxForStdin is { } live
                        ? await ReplCommands.ApplyMcpSettingsAsync(live, server, CancellationToken.None)
                        : "")).ToList();

            explorerTools = fsFunctions.Where(f => ExplorerToolSets.FileSystemRead.Contains(f.Name))
                .Concat(toolsByCategory["Search"])
                .Concat(shellFunctions.Where(f => ExplorerToolSets.ShellRead.Contains(f.Name)))
                .Concat(gitFunctions.Where(f => ExplorerToolSets.GitRead.Contains(f.Name)))
                .ToList();

            // Curated default: ship only the common, low-risk subset by default (see
            // CoreFileSystemTools/CoreShellTools/CoreGitTools). The rest — destructive,
            // remote, and background-job tools — is available via --plugins Extended.
            toolsByCategory["FileSystem"] = fsFunctions.Where(f => CoreFileSystemTools.Contains(f.Name)).ToList();
            toolsByCategory["Shell"]      = shellFunctions.Where(f => CoreShellTools.Contains(f.Name)).ToList();
            toolsByCategory["Git"]        = gitFunctions.Where(f => CoreGitTools.Contains(f.Name)).ToList();
        }

        var initialTools = toolsByCategory.Values.SelectMany(v => v).ToList();

        // Shared across every client this session builds (this one, the subagent's below, and
        // any later /provider or /model rebuild) so adaptive-trim signals from any of them are
        // visible to ReplTurn's post-turn forced-compaction check — see ReplSessionContext.
        var adaptiveTrimTracker = new AdaptiveTrimTracker();
        adaptiveTrimTracker.Meter.Lifetimes = new CacheLifetimes(CacheLifetimes.DefaultPath);
        adaptiveTrimTracker.Policy.Mode = userCfg?.Context?.IsFixed == true ? ContextPolicyMode.Fixed : ContextPolicyMode.Adaptive;

        var startedAt  = snapshot?.StartedAt  ?? DateTime.UtcNow;
        var eventsPath = FuseraftPaths.ExpandSessionPaths(
            FuseraftPaths.LocalReplEventsLog, sessionId, FuseraftPaths.ProjectSlug(cwd));

        // Constructed here — earlier than everything else that depends on sessionId/cwd below —
        // specifically so the very first client this session builds can receive it. Every other
        // ReplFactory.BuildClient call site (/provider, /model, subagent rebuilds) already
        // passes ctx.Emitter; this was the one gap, since ctx doesn't exist yet this early in
        // startup. Without it, inner_call_context/model_call/model_response are never emitted
        // for the session's main client — only tool_call/tool_result (which ReplTurn emits
        // directly) show up in the event log.
        using var emitter = new EventEmitter(eventsPath);
        emitter.SetSessionId(sessionId);

        // OTel export — off unless the user has set telemetry.otlpEndpoint (fuseraft settings
        // set telemetry.otlpEndpoint <url>). `fuseraft run` has had this since FuseraftTelemetry
        // was added; the REPL never did, despite several of the exported instruments
        // (fuseraft.hitl.escalations/rejections, fuseraft.compaction.count,
        // fuseraft.context_budget.warnings/cutovers) describing REPL-native concepts
        // (/hitl, /compact, ContextBudgetManager) more than fuseraft run ones. TelemetryEventHook
        // listens on the same EventEmitter every REPL subsystem already emits through, so no
        // other call site needs to change.
        using var telemetry = FuseraftTelemetry.Create(userCfg?.Telemetry, orchestrationName: "fuseraft-repl");
        if (telemetry is not null)
            emitter.RegisterHook(new TelemetryEventHook(telemetry));

        IChatClient client;
        try
        {
            client = ReplFactory.BuildClient(modelConfig, factory, initialTools.Count > 0, adaptiveTrimTracker, emitter, tools: initialTools, limits: ReplLimits.From(userCfg?.Repl).CappedAt(project.MaxTurnInputTokens));
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ Could not create chat client:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        if (!settings.NoTools)
        {
            // Skill discovery/parsing/validation and the load_skill/read_skill_resource/
            // run_skill_script tools all come from Microsoft.Agents.AI's AgentFileSkillsSource/
            // AgentSkillsProvider — the same classes orchestration uses — via a throwaway
            // ChatClientAgent wrapping the client just built above.
            // The library scans again when a skill folder changes, so a skill installed mid-chat is used at once.
            skillLibrary = await ReplSkillLibrary.CreateAsync(
                client, loggerFactory, FuseraftSkillsSources.GetDefaultSearchDirs(), userCfg?.Skills, cancellationToken);
            discoveredSkills = skillLibrary.Skills;
            skillsCatalog    = skillLibrary.Catalog;
            if (skillLibrary.Tools.Count > 0)
                toolsByCategory["Skills"] = [.. skillLibrary.Tools];
        }

        ReplSessionPlugin? replSessionPlugin = null;
        List<IHasArtifact>  activePlugins    = [];
        if (!settings.NoTools)
        {
            replSessionPlugin = new ReplSessionPlugin(sessionId, startedAt, modelId, cwd);
            var sessionFunctions = PluginRegistry.GetFunctionsFromObject(replSessionPlugin).ToList();
            toolsByCategory["Session"] = sessionFunctions.Where(f => CoreSessionTools.Contains(f.Name)).ToList();
            sessionDiagnosticTools = sessionFunctions.Where(f => SessionDiagnosticTools.Contains(f.Name)).ToList();

            var enabled = enabledPlugins;
            var slug    = FuseraftPaths.ProjectSlug(cwd);

            fsPluginForCategory?.EnableUndoSnapshots(
                FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionUndoSnapshots, sessionId, slug));

            // Optional plugins are built whether or not they're on, so the tools menu (or /tools enable) can turn one on
            // mid-chat; ReplToolState.Defaults leaves off the ones neither repl.plugins nor --plugins names. Their
            // constructors only record paths, and the system prompt's folder map names only those on from the start.
            toolsByCategory["Http"] = PluginRegistry.GetFunctionsFromObject(new HttpPlugin(approveToolAction("Http"))).ToList();
            // Chrome starts on the first browser_ call, not here.
            browserPlugin = new BrowserPlugin(userCfg?.Browser, approveToolAction("Http"));
            toolsByCategory["Browser"] = PluginRegistry.GetFunctionsFromObject(browserPlugin).ToList();
            // Only with a backend to search: a tool that can only fail would just cost the model a call.
            if (WebSearchBackend.Resolve(userCfg?.WebSearch, Environment.GetEnvironmentVariable, modelConfig.Provider) is { } searchBackend)
                toolsByCategory["WebSearch"] = searchBackend.Provider == WebSearchConfig.Anthropic
                    ? [new HostedWebSearchFunction()]
                    : PluginRegistry.GetFunctionsFromObject(new WebSearchPlugin(searchBackend)).ToList();
            // Only with a server configured; each starts the first time a tool needs it.
            if (userCfg?.Lsp?.Servers is { Count: > 0 } lspServers)
            {
                lspManager = new fuseraft.Infrastructure.Lsp.LspManager(sandboxRoot ?? cwd, lspServers);
                toolsByCategory["Lsp"] = PluginRegistry.GetFunctionsFromObject(new LspPlugin(lspManager, fsDenyPatterns, () => includedRoots.Snapshot())).ToList();
                explorerTools?.AddRange(toolsByCategory["Lsp"]); // read-only, so /explore and /delegate get them too
            }
            toolsByCategory["Documents"] = [
                .. PluginRegistry.GetFunctionsFromObject(new DocumentPlugin(sandboxRoot, fsDenyPatterns)),
                .. PluginRegistry.GetFunctionsFromObject(new DocumentWriterPlugin(sandboxRoot, approveToolAction("FileSystem"), approveFileWrite, includedRoots, fsDenyPatterns)),
            ];

            if (fsFunctions is not null && shellFunctions is not null && gitFunctions is not null)
                toolsByCategory["Extended"] = fsFunctions.Where(f => !CoreFileSystemTools.Contains(f.Name))
                    .Concat(shellFunctions.Where(f => !CoreShellTools.Contains(f.Name)))
                    .Concat(gitFunctions.Where(f => !CoreGitTools.Contains(f.Name)))
                    .ToList();

            void AddArtifactPlugin(string category, IHasArtifact plugin)
            {
                toolsByCategory[category] = PluginRegistry.GetFunctionsFromObject(plugin).ToList();
                if (enabled.Contains(category)) activePlugins.Add(plugin);
            }
            AddArtifactPlugin("Changes", new ChangesPlugin(FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalChanges, slug)));
            AddArtifactPlugin("Chatroom", new ChatroomPlugin("repl", FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalChatroom, sessionId, slug)));
            AddArtifactPlugin("SessionContext", new SessionContextPlugin(FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionContext, sessionId, slug)));
            AddArtifactPlugin("Scratchpad", new ScratchpadPlugin("repl", FuseraftPaths.ExpandSessionPaths(FuseraftPaths.LocalSessionScratchpad, sessionId, slug)));

            var managedMcp = ManagedMcpServers.Load(out var managedMcpError);
            if (managedMcpError is not null)
                AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(managedMcpError)}[/]");
            var mcpServers = ManagedMcpServers.Merge(ReplMcpServerStore.Load(), managedMcp);
            // Approved extensions' servers come after yours and the launcher's, which keep their names.
            mcpServers = ManagedMcpServers.Merge(mcpServers, extensions.Where(e => e.RunnablesApproved)
                .SelectMany(e => fuseraft.Core.Extensions.ExtensionStore.McpServers(e.Directory, out _)));
            // A project's approved servers come after yours and the launcher's, which keep their names.
            foreach (var server in project.McpServers)
            {
                if (mcpServers.Any(s => s.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    var msg = $"{ProjectSettings.FileName}'s MCP server {server.Name} isn't connected: you have a server of that name.";
                    if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = msg });
                    else AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(msg)}[/]");
                }
                else mcpServers.Add(server);
            }
            foreach (var server in mcpServers.Where(s => s.IsEnabled))
            {
                try
                {
                    AnsiConsole.MarkupLine($"[dim]Connecting MCP server '{Markup.Escape(server.Name)}'…[/]");
                    // Without the logger, as /mcp add makes it: the REPL says what's connecting itself.
                    mcpManager ??= new McpSessionManager();
                    ReplCommands.WarnUnsetEnvTokens(server);
                    var (_, mcpTools) = await mcpManager.ConnectSingleAsync(server, cancellationToken);
                    ReplCommands.WarnUnknownToolNames(server.Name, mcpManager);
                    var manager = mcpManager;
                    toolsByCategory[$"mcp:{server.Name}"] = ReplMcpApproval.Gate(server.Name,
                        ReplMcpFailures.Wrap(server.Name, mcpTools, () => manager.IsRunning(server.Name)),
                        approveToolAction($"MCP {server.Name}"));
                }
                catch (Exception ex)
                {
                    AnsiConsole.MarkupLine(
                        $"[yellow]⚠ Could not connect MCP server '{Markup.Escape(server.Name)}':[/] {ReplCommands.ConnectFailure(ex, server)}");
                }
            }
        }

        if (botMode is not null && !settings.NoTools)
            foreach (var (category, tools) in botMode.ToolCategories(stdinPump is null ? null : (team, task, resume, item, ct) =>
                         stdinPump.ReadTeamRunResponseAsync(ct, () => ReplJsonBridge.Emit(new { type = "team_run_request", team, task, resume, item }))))
                toolsByCategory[category] = [.. tools];

        // Built before the wrap loop below so subagent_explore/subagent_locate/subagent_delegate
        // get the same ToolResultLoggingFilter/ToolResultOffloadFilter treatment as every other
        // REPL tool, and so the model can call them directly instead of only via /explore, /locate,
        // and /delegate.
        // Live-tested against grok-4.3 with ~58 tools registered (2026-06-30): no empty
        // completions — the historical "54-tool" concern from commit cf897d2 did not reproduce.
        if (explorerTools is not null)
        {
            // Subagents get the user's tool hooks too, so /delegate can't step around a preToolUse hook.
            if (hooks is not null) explorerTools = hooks.Wrap(explorerTools);
            // Delegate gets exactly the write-capable tool set the parent REPL agent itself has
            // (Core, plus Extended if the user opted in) — never more. It never receives the
            // Subagent category, so it cannot recursively call subagent_delegate.
            var delegateTools = fsFunctions!.Where(f => CoreFileSystemTools.Contains(f.Name))
                .Concat(toolsByCategory["Search"])
                .Concat(shellFunctions!.Where(f => CoreShellTools.Contains(f.Name)))
                .Concat(gitFunctions!.Where(f => CoreGitTools.Contains(f.Name)))
                .ToList();
            if (enabledPlugins.Contains("Extended"))
            {
                delegateTools.AddRange(fsFunctions!.Where(f => !CoreFileSystemTools.Contains(f.Name)));
                delegateTools.AddRange(shellFunctions!.Where(f => !CoreShellTools.Contains(f.Name)));
                delegateTools.AddRange(gitFunctions!.Where(f => !CoreGitTools.Contains(f.Name)));
            }

            // Allow subagent tool calls (/explore, /locate, /delegate) to run on a different,
            // cheaper model than the main REPL chat — mirrors AgentConfig.SubagentModel, which
            // does the same for orchestration agents.
            var subagentModel    = project.SubagentModel ?? userCfg?.Subagent?.Model;
            var subagentModelCfg = !string.IsNullOrEmpty(subagentModel)
                ? ReplFactory.ResolveOverrideModel(factory, modelConfig, subagentModel, userCfg?.Subagent?.Provider, userCfg?.Subagent?.Endpoint, userCfg?.Subagent?.ApiKeyEnvVar)
                : modelConfig;
            if (userCfg?.Subagent?.ReasoningEffort is { Length: > 0 } subagentEffort)
                subagentModelCfg = subagentModelCfg with { ReasoningEffort = subagentEffort };

            // User-defined agents (.fuseraft/agents/*.md, .agents/agents/*.md, and the user-level
            // equivalents). Loaded here rather than lazily so the model's tool list — which enumerates
            // them — is complete from the first turn.
            var agentLoad = SubagentDefinitionLoader.LoadFromDirectories(SubagentDefinitionLoader.DefaultSearchDirs(cwd));

            subagent = new SubagentPlugin(
                ReplFactory.BuildClient(subagentModelCfg, factory, explorerTools.Count > 0, adaptiveTrimTracker, emitter, tools: explorerTools),
                explorerTools,
                eventEmitter:     emitter,
                parentAgentName:  "repl",
                maxToolCalls:     userCfg?.Subagent?.ExploreMaxIterations ?? 0,
                delegateMaxToolCalls: userCfg?.Subagent?.DelegateMaxIterations ?? 0,
                exploreTimeoutMinutes:  userCfg?.Subagent?.ExploreTimeoutMinutes  ?? 0,
                locateTimeoutMinutes:   userCfg?.Subagent?.LocateTimeoutMinutes   ?? 0,
                delegateTimeoutMinutes: userCfg?.Subagent?.DelegateTimeoutMinutes ?? 0,
                maxParallelExplores:    userCfg?.Subagent?.MaxParallelExplores ?? 0,
                delegateTools:    hooks?.Wrap(delegateTools) ?? delegateTools,
                diagnosticTools:  sessionDiagnosticTools,
                customAgents:     agentLoad.Definitions,
                customAgentClientFactory: model => ReplFactory.BuildClient(
                    factory.Resolve(new ModelConfig { ModelId = model }), factory,
                    explorerTools.Count > 0, adaptiveTrimTracker, emitter, tools: explorerTools));
            toolsByCategory["Subagent"] = subagent.GetFunctions().ToList();
            if (subagent.BuildRunAgentTool() is { } runAgentTool)
                toolsByCategory["Subagent"].Add(runAgentTool);
            agentProblems = [.. agentLoad.Problems, .. subagent.CustomAgentProblems];

        }

        // Wrap every tool category (see ReplSessionContext.WrapTool).
        var toolArtifactStore = new ToolResultArtifactStore(toolArtifactsDir, emitter);
        foreach (var key in toolsByCategory.Keys.ToList())
            toolsByCategory[key] = toolsByCategory[key]
                .Select(f => ReplSessionContext.WrapTool(f, emitter, toolArtifactStore, hooks))
                .ToList();

        // Recompute now that Subagent and the optional plugins are registered, counting only what the saved
        // defaults leave on, so the session-start event, system prompt, and startup banner report the true count.
        var startDisabled = project.DisabledTools.Concat(ReplProfile.Disabled(profile)).ToList();
        var (startOffCategories, startOffTools) = ReplToolState.Defaults(userCfg?.Repl, startPlugins, toolsByCategory, startDisabled);
        initialTools = toolsByCategory.Where(kv => !startOffCategories.Contains(kv.Key))
            .SelectMany(kv => kv.Value).Where(f => !startOffTools.Contains(f.Name)).ToList();

        await emitter.EmitAsync(EventTypes.SessionStart, payload: new
        {
            model         = modelId,
            cwd,
            tools_enabled = !settings.NoTools,
            tool_count    = initialTools.Count,
            resumed       = snapshot is not null,
            yolo          = yolo,
            hitl_default  = hitlState.Enabled,
        });

        var memoryStore   = MemoryStore.ForRepl();
        var memoryEntries = await memoryStore.LoadAllAsync(cwd);
        var memoryBlock   = memoryEntries.Count > 0
            ? await memoryStore.BuildPromptBlockAsync(cwd)
            : null;
        var systemPrompt = new SystemPromptBuilder()
            .AddIdentity(modelId, initialTools.Count, settings.SystemPrompt, profile)
            .AddBot(botMode?.PromptBlock())
            .AddToolGuidance(initialTools.Count, profile)
            .AddOsEnvironment()
            .AddIncludedRoots(includedRoots.Snapshot())
            .AddProjectInstructions(cwd, userCfg?.Instructions)
            .AddSkills(skillsCatalog)
            .AddMemory(memoryBlock)
            .AddSessionInfo(sessionId, startedAt, initialTools.Count, activePlugins)
            .Build()
            + ReplOutputStyles.Block(ReplOutputStyles.Find(cwd, userCfg?.Repl?.OutputStyle));

        if (!jsonMode && hooks is not null)
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(hooks.Summary())}[/]");
        if (!jsonMode && userCfg?.Repl?.SaveChats == false)
            AnsiConsole.MarkupLine("[dim]This chat won't be saved (repl.saveChats is off): no resume, and its files are deleted when it ends.[/]");
        if (userCfg?.Repl?.KeepChatsDays is { } keepDays)
            _ = Task.Run(() => ReplChats.DeleteOlderThanAsync(DateTime.UtcNow.AddDays(-keepDays), keep: sessionId));

        if (!jsonMode && !noBanner)
        {
            var pluginNames = ReplToolState.HeaderPlugins(toolsByCategory.Keys, startOffCategories, memoryBlock is not null);

            MessageRenderer.RenderReplHeader(
                modelId, cwd, pluginNames, sessionId,
                memoryCount:   memoryEntries.Count,
                skillCount:    discoveredSkills.Count,
                branch:        TryGetGitBranch(cwd),
                eventsPath:    verbose ? eventsPath : null,
                includedRoots: includedRoots.Snapshot(),
                shell:         shellContainer is not null ? $"in a container · {shellContainer.Image} · {(shellContainer.Network ? "network on" : "no network")}"
                             : osSandbox is not null ? $"OS sandbox · {osSandbox.Describe()}" : null);
        }

        // The user's own /commands: loaded now for completion and the host's command list, again each time one runs.
        ReplCommands.LoadCustomCommands(cwd);

        var ctx = new ReplSessionContext(
            cwd, sessionId, startedAt, modelId, modelConfig, userCfg, client,
            factory, keyStore, emitter, eventsPath,
            memoryStore, toolsByCategory, systemPrompt, pendingSave, adaptiveTrimTracker,
            verbose: verbose, subagent: subagent, undoStore: fsPluginForCategory?.UndoStore,
            hitlState: hitlState)
        {
            JsonMode    = jsonMode,
            Exec        = settings.Exec?.Run,
            Skills      = discoveredSkills,
            SkillLibrary = skillLibrary,
            SkillsCatalogInPrompt = skillsCatalog,
            BotMode     = botMode,
            LoggerFactory = loggerFactory,
            Todo        = todoPlugin,
            KeyStored   = keyStored,
            NoBanner    = noBanner,
            MemoryCount = memoryEntries.Count,
            McpManager  = mcpManager,
            Lsp         = lspManager,
            Browser     = browserPlugin,
            Hooks       = hooks,
            StdinPump   = stdinPump,
            AgentProblems = agentProblems,
            FileWriteStats = fileWriteStats,
            FileWriteDiffs = fileWriteDiffs,
            ShellContainer = shellContainer,
            IncludedRoots  = includedRoots.Snapshot,
            Approvals      = approvals,
            ApproveToolAction = approveToolAction,
            Yolo           = yolo,
            ToolArtifactStore = toolArtifactStore,
            Connection     = connection,
            FlagPlugins    = startPlugins,
            // A profile's tool changes are the chat's, like a project's: /tools save doesn't copy them into every chat.
            ProjectPlugins = [.. project.Plugins, .. ReplProfile.Plugins(profile)],
            ProjectMaxTurnInputTokens = project.MaxTurnInputTokens,
            ProjectMemoryModel = project.MemoryModel,
            ProjectMcpServers = [.. project.McpServers],
            ProjectDisabledTools = startDisabled,
            Profile        = profile,
        };
        toolArtifactStore.ThresholdProvider = () => adaptiveTrimTracker.Policy.OffloadThresholdChars(ctx.ContextTokenBudget);
        if (!noBanner && !ReplTips.Seen().Contains("resume"))
        {
            var earlierHere = (await ReplSessionSnapshot.ListAsync(cancellationToken))
                .Count(s => s.Bot is null && s.SessionId != sessionId && string.Equals(s.Cwd, cwd, PathComparison));
            ReplTips.Show(ctx, ReplTips.AtStart(earlierHere, resumed: settings.Resume is { IsSet: true }, ReplTips.Seen()));
        }
        approvalPolicy.Emitter      = emitter;
        approvalPolicy.CreateClient = () => ReplFactory.CreateSideCallClient(ctx);
        ctx.DisabledCategories.UnionWith(startOffCategories);
        ctx.DisabledTools.UnionWith(startOffTools);
        if (botMode is not null)
        {
            botMode.ApplyTools(toolsByCategory, ctx.DisabledCategories, ctx.DisabledTools);
            botMode.RecordSession(sessionId);
            ctx.Bot = botMode.Bot.Name;
            foreach (var unknown in botMode.UnknownTools(toolsByCategory))
            {
                var msg = $"{botMode.Bot.Name}: tools lists '{unknown}', which this session doesn't have.";
                if (jsonMode) ReplJsonBridge.Emit(new { type = "warning", text = msg });
                else AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(msg)}[/]");
            }
        }
        ctx.ChatOptions = ctx.BuildChatOptions();
        ctxForStdin = ctx;
        if (tui is not null)
        {
            tui.Skills = () => ctx.LineReader.SkillSlugs;
            var keys = fuseraft.Cli.Tui.PromptKeyBindings.FromFile();
            foreach (var problem in keys.Problems)
                AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(problem)}[/]");
            tui.ConfigureEditor(keys, string.Equals(userCfg?.Repl?.EditorMode, "vim", StringComparison.OrdinalIgnoreCase));
            // @ completion offers what the FileSystem tools could read: nothing a deny rule covers.
            var denyMatcher = fsPluginForCategory?.DenyMatcher;
            tui.Files = new FileIndex(cwd, path => FileSystemSandbox.MatchesDenyRule(denyMatcher, Path.Combine(cwd, path), cwd)).Warm();
            emitter.RegisterHook(new SubagentEventHook(tui));
        }
        else if (jsonMode)
        {
            emitter.RegisterHook(new SubagentBridgeHook());
            ReplInput.Bridge = stdinPump;
        }

        // Subagents (built-in and user-defined) may only use what the session itself currently allows,
        // so /safe-mode and /tools restrict cannot be sidestepped by delegating.
        if (subagent is not null) subagent.ToolGate = ctx.IsToolAllowed;
        stdinPump?.Start();

        // A persisted safe-mode default engages the real category-disable logic (not just the
        // bool) so it actually blocks Shell/Git/Http like a manual `/safe-mode on` would.
        // Skipped in the VS Code webview bridge, matching how NoBanner is jsonMode-gated above.
        if (!jsonMode && !yolo && userCfg?.Repl?.SafeModeDefault == true)
            await ReplCommands.CmdSafeModeAsync(ctx, "on");
        // A project's safe mode holds in every host, and against a saved repl.yolo; only an explicit --yolo skips it.
        if (project.SafeMode && !settings.Yolo && !ctx.SafeMode)
        {
            if (jsonMode)
            {
                await ReplConsole.QuietlyAsync(() => ReplCommands.CmdSafeModeAsync(ctx, "on"));
                ReplJsonBridge.Emit(new { type = "info", text = $"Safe mode is on: {ProjectSettings.FileName} asks for it." });
            }
            else
            {
                await ReplCommands.CmdSafeModeAsync(ctx, "on");
                AnsiConsole.MarkupLine($"[dim]({Markup.Escape(ProjectSettings.FileName)} asks for safe mode.)[/]");
            }
        }

        if (!settings.NoTools)
        {
            foreach (var tool in new object?[] { fsPluginForCategory, shellPlugin, todoPlugin })
            {
                if (tool is ITurnResettable resettable)
                    ctx.TurnResettables.Add(resettable);
            }
        }

        if (discoveredSkills.Count > 0)
            ctx.LineReader.SetSkillSlugs([.. discoveredSkills.Select(s => s.Frontmatter.Name)]);

        // Wire the compact_context and get_context_status tools now that ctx is available.
        replSessionPlugin?.SetCompactDelegate(async (focus, ct) =>
        {
            if (ReplCommands.CompactionNotNeeded(ctx) is { } notNeeded)
                return notNeeded;
            var (success, errorReason, before, after) =
                await ReplCommands.CompactHistoryAsync(ctx, focus, ct);
            if (!success)
                return errorReason == "cancelled"
                    ? "Compaction cancelled."
                    : $"ERROR: Compaction failed: {errorReason}";
            return $"Context compacted. Token estimate: {before:N0} → {after:N0} " +
                   $"(freed ~{before - after:N0} tokens). " +
                   $"The compact summary is now the active context. Continue the current task from here.";
        });
        replSessionPlugin?.SetStatusDelegate(
            () => (ctx.EstimateTokens(), ctx.ContextTokenBudget, ctx.TurnIndex));
        fsPluginForCategory?.SetReadBudgetSource(() => ctx.ReadBudgetChars);

        if (snapshot is not null)
        {
            var restored = snapshot.RestoreHistory();
            // Keep system prompt current (updated memories / AGENTS.md).
            if (restored.Count > 0 && restored[0].Role == ChatRole.System)
                restored[0] = new ChatMessage(ChatRole.System, systemPrompt);
            ctx.History.Clear();
            ctx.History.AddRange(restored);
            ReplTurn.RepairDanglingToolCalls(ctx.History);
            ctx.RestoreLoadedTools();
            ctx.TurnIndex = snapshot.TurnIndex;
            ctx.LastExtractedTurnIndex = snapshot.LastExtractedTurnIndex ?? -1;
            ctx.Title = snapshot.Title;
            ctx.AutoTitle = snapshot.AutoTitle;

            if (snapshot.TodoItems is { Length: > 0 } restoredTodoItems)
                todoPlugin?.Restore(restoredTodoItems);

            if (!jsonMode)
            {
                AnsiConsole.MarkupLine(
                    $"[dim]  Resuming session [bold]{Markup.Escape(sessionId)}[/] · {snapshot.TurnIndex} turn{(snapshot.TurnIndex == 1 ? "" : "s")} · " +
                    $"started {Markup.Escape(snapshot.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))}[/]");
            }

            ReplReplay.ShowOnRestore(ctx);

            // Restore plan execution state so a crash mid-plan is transparent on resume.
            if (snapshot.ExecutionQueue is { Length: > 0 })
            {
                foreach (var e in snapshot.ExecutionQueue)
                    ctx.ExecutionQueue.Enqueue((e.Step, e.Total));
                if (!jsonMode)
                    AnsiConsole.MarkupLine(
                        $"[dim]  Plan in progress: {snapshot.ExecutionQueue.Length} step{(snapshot.ExecutionQueue.Length == 1 ? "" : "s")} queued — resuming automatically[/]");
            }
            else if (snapshot.PendingPlan is { Length: > 0 })
            {
                ctx.CurrentPlan = snapshot.PendingPlan;
                if (!jsonMode)
                    AnsiConsole.MarkupLine(
                        $"[dim]  Pending plan restored ({snapshot.PendingPlan.Length} step{(snapshot.PendingPlan.Length == 1 ? "" : "s")}). Run /execute to start.[/]");
            }
            if (snapshot.HaltedAt is not null)
            {
                ctx.HaltedAt = (snapshot.HaltedAt.Step, snapshot.HaltedAt.Total);
                if (snapshot.HaltedRemaining is { Length: > 0 })
                    foreach (var e in snapshot.HaltedRemaining)
                        ctx.HaltedRemaining.Enqueue((e.Step, e.Total));
                ctx.HaltedToolCalls = [.. snapshot.HaltedToolCalls ?? []];
                ctx.RecoveryHint    = snapshot.RecoveryHint;
                if (!jsonMode)
                    AnsiConsole.MarkupLine(
                        $"[yellow]  ⚠ Plan halted at step {snapshot.HaltedAt.Step.Step} of {snapshot.HaltedAt.Total}. Run /recover or /resume.[/]");
            }

            ctx.LastGoal = GoalRecord.FromSaved(snapshot.Goal);
            ReplCommands.AnnounceRestoredGoal(ctx);

            if (!jsonMode) AnsiConsole.WriteLine();
        }

        if (jsonMode)
        {
            ReplJsonBridge.Emit(ReadyEvent(sessionId, modelId, ctx.Title, ctx.AutoTitle, botMode?.Bot.Name, profile));
            ReplJsonBridge.Emit(ReplToolState.Event(ctx, userCfg?.Repl));
            if (todoPlugin?.Snapshot() is { Count: > 0 } restoredTodo)
                ReplJsonBridge.Emit(ReplJsonBridge.TodoEvent(restoredTodo));
        }

        // Write a seed snapshot immediately so this session appears in the sessions list
        // even if the process dies before the first turn completes.
        if (snapshot is null)
            _ = ReplTurn.SaveSnapshotAsync(ctx);

        try
        {
            if (hooks is not null)
                ctx.PendingHookContext = await hooks.SessionStartedAsync(snapshot is null ? "startup" : "resume", cancellationToken);
            await ReplTurn.RunAsync(ctx, cancellationToken);
        }
        finally
        {
            // In a finally so an unhandled exception out of the turn loop still releases MCP
            // connections (stdio ones are real child processes — leaked for the rest of the
            // process's life otherwise), records SessionEnd, and extracts memories, instead of
            // silently skipping all three. EmitAsync and ExtractMemoriesOnExitAsync already
            // swallow their own exceptions internally; DisposeAsync is wrapped here the same
            // way it always was, best-effort, since the session is ending regardless.
            ReplInput.Screen?.Ending();
            if (ctx.Browser is not null)
            {
                try { await ctx.Browser.DisposeAsync(); }
                catch { /* best-effort: the session is ending */ }
            }
            if (ctx.Lsp is not null)
            {
                try { await ctx.Lsp.DisposeAsync(); }
                catch { /* best-effort: the session is ending */ }
            }
            if (ctx.McpManager is not null)
            {
                try { await ctx.McpManager.DisposeAsync(); }
                catch { /* best-effort — session is ending regardless */ }
            }

            if (ctx.Exec is { } finished)
            {
                finished.SessionId = ctx.SaveChats ? ctx.SessionId : null;
                finished.Usage     = (ctx.CumulativeInputTokens, ctx.CumulativeOutputTokens, ctx.CumulativeCacheReadTokens);
                finished.CostUsd   = ctx.CumulativeCostUsd;
            }
            await emitter.EmitAsync(EventTypes.SessionEnd, payload: new { turns = ctx.TurnIndex });
            if (hooks is not null) await hooks.SessionEndedAsync(ctx.TurnIndex);
            if (ReplBackgroundTasks.StopAll(ctx) is > 0 and var stoppedTasks)
                Notice($"Stopped {stoppedTasks} background task(s) still running; their worktrees are kept (git worktree list).");
            if (chatTree is not null)
            {
                Directory.SetCurrentDirectory(chatTree.RepoRoot);
                Notice(ReplWorktrees.Remove(chatTree, force: false) is { } kept
                    ? $"{kept} Merge it with git merge {chatTree.Branch}, or drop it with git worktree remove --force {chatTree.Path} && git branch -D {chatTree.Branch}."
                    : $"Removed the worktree: nothing changed on {chatTree.Branch}.");
            }
            void Notice(string text)
            {
                if (jsonMode) ReplJsonBridge.Emit(new { type = "info", text });
                else AnsiConsole.MarkupLine($"[dim]{Markup.Escape(text)}[/]");
            }
            await ReplTurn.ExtractMemoriesOnExitAsync(ctx);
        }

        // Post-session skill curation (best-effort — never fails the session), after any a /clear started.
        if (ctx.CurationTask is { } earlier)
            await earlier;
        if (userCfg?.SkillCuration?.Enabled == true)
            await ReplSkillCuration.RunAsync(ctx, [.. ctx.History], ctx.SessionId, userCfg.SkillCuration, loggerFactory, report: !jsonMode);

        // Last, after everything that might still write to the chat's log or folder.
        if (!ctx.SaveChats)
            foreach (var id in ctx.UsedSessionIds)
                ReplChats.DeleteFiles(id, cwd);

        if (jsonMode)
            ReplJsonBridge.Emit(new { type = "session_end" });
        else
        {
            AnsiConsole.MarkupLine("[dim]Session ended.[/]");
            if (ctx.SaveChats)
                AnsiConsole.MarkupLine(
                    $"[dim]Resume with:[/] fuseraft --resume {Markup.Escape(ctx.SessionId)}");
            else
                AnsiConsole.MarkupLine("[dim]Nothing was saved (repl.saveChats is off).[/]");
        }
        return 0;
    }

    // -------------------------------------------------------------------------
    // Private setup helpers
    // -------------------------------------------------------------------------

    // Loads Security (ShellPolicy + FileSystemPermissions, etc.) from the default orchestration
    // config in the working directory, if one exists. Uses OrchestratorConfigLoader.LoadSecurityConfig
    // which binds only Orchestration.Security and does NOT run ResolveAgentFiles — a missing agent
    // file therefore cannot silently drop the policy.
    private SecurityConfig? TryLoadDefaultSecurityConfig()
    {
        var candidates = new[]
        {
            Path.Combine(Directory.GetCurrentDirectory(), ".fuseraft", "config", "orchestration.yaml"),
            Path.Combine(Directory.GetCurrentDirectory(), ".fuseraft", "config", "orchestration.json"),
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var security = OrchestratorConfigLoader.LoadSecurityConfig(path);
                if (security is not null)
                    return security;
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger<ReplCommand>().LogDebug(
                    ex, "Failed to load security config from '{Path}' — REPL will proceed without it.", path);
            }
        }

        return null;
    }

    /// <summary>
    /// The config a host's --model completes: a new one when there's no config file, or the file's when it has settings
    /// but no model yet, as after <c>fuseraft settings set</c> or the VS Code settings panel on a fresh install.
    /// </summary>
    // The bridge has more than one host, so its setup errors name each one's way to fix them.
    internal const string HostSetupHint =
        "In VS Code, run the fuseraft: Configure fuseraft command; in fuseraft-web, give the chat's model profile its API key; or run fuseraft repl in a terminal to set one up.";

    /// <summary>
    /// The host's model as the config, when the config names none. Its endpoint comes too, so a server on this machine or
    /// the local network counts as set up without a key, as it does when saved.
    /// </summary>
    internal static UserConfig? WithHostModel(UserConfig? userCfg, string? model, string? provider, string? endpoint = null)
    {
        if (string.IsNullOrWhiteSpace(model)) return userCfg;
        userCfg ??= new UserConfig();
        if (string.IsNullOrWhiteSpace(userCfg.ModelId))
        {
            userCfg.ModelId = model.Trim();
            if (!string.IsNullOrWhiteSpace(provider)) userCfg.Provider = provider.Trim();
            if (!string.IsNullOrWhiteSpace(endpoint)) userCfg.Endpoint = endpoint.Trim();
        }
        return userCfg;
    }

    private static string? ResolveModelId(ReplSettings settings, UserConfig? userCfg)
    {
        var modelId = settings.Model?.Trim();
        if (!string.IsNullOrEmpty(modelId)) return modelId;
        if (userCfg?.IsConfigured == true) return userCfg.ModelId;
        foreach (var (env, id) in fuseraft.Cli.EnvironmentKey.Recommended)
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(env)))
                return id;
        return null;
    }

    internal static string? TryGetGitBranch(string cwd)
    {
        try
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName               = "git",
                Arguments              = "rev-parse --abbrev-ref HEAD",
                WorkingDirectory       = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false,
                CreateNoWindow         = true,
            });
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            proc.StandardError.ReadToEnd();
            proc.WaitForExit(1000);
            return proc.ExitCode == 0 && !string.IsNullOrEmpty(output) && output != "HEAD" ? output : null;
        }
        catch { return null; }
    }

    /// <summary>The shell commands' environment policy from <c>shell.*</c>; null when they inherit everything.</summary>
    internal static ShellEnvironmentPolicy? ShellPolicyFrom(ShellConfig? shell) =>
        shell is null || shell.IsEmpty ? null : new ShellEnvironmentPolicy(
            coreOnly:       string.Equals(shell.InheritEnv, ShellConfig.InheritCore, StringComparison.OrdinalIgnoreCase),
            exclude:        shell.ExcludeEnv,
            excludeSecrets: shell.ExcludeSecretEnv == true);

}
