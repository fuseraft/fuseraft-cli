using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Subagents;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Context;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Infrastructure.Storage;

namespace fuseraft.Cli.Commands;

public sealed class SettingsSetSettings : CommandSettings
{
    [CommandArgument(0, "[key]")]
    [Description("Dotted setting key, e.g. provider.modelId, sampling.temperature, repl.noBanner. Run without arguments to list valid keys.")]
    public string Key { get; set; } = string.Empty;

    [CommandArgument(1, "[value]")]
    [Description("New value. Pass an empty string (\"\") to clear a value back to its default.")]
    public string? Value { get; set; }

    [CommandOption("--json")]
    [Description("Print the updated setting, or the error, as one JSON object on stdout (see docs/protocol.md).")]
    public bool Json { get; set; }

    [CommandOption("--project")]
    [Description("Set it in this project's .fuseraft/settings.json instead of the global config: provider.headers.<name>, provider.modelId, repl.safeMode, repl.sandbox, repl.disabledTools, repl.maxTurnInputTokens, repl.approvalPolicy, repl.plugins, subagent.model, memory.model, security.fileSystemDeny, security.shellDeny or security.denyCredentialFiles. Settings that cost money or loosen a protection wait until you approve the file (fuseraft settings trust).")]
    public bool Project { get; set; }
}

/// <summary>
/// Sets one field of the global <c>~/.fuseraft/settings.json</c> file by dotted key. Creates the file
/// (with everything else left at its default) if it doesn't exist yet — a non-interactive
/// alternative to the REPL's <c>/provider setup</c> wizard, useful for scripting/CI.
/// </summary>
public sealed class SettingsSetCommand : Command<SettingsSetSettings>
{
    public override int Execute(CommandContext context, SettingsSetSettings settings, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(settings.Key))
        {
            if (settings.Json) return WireProtocol.WriteError("A setting key is required. Run fuseraft settings show --json to list them.");
            PrintValidKeys();
            return 0;
        }

        var key   = settings.Key.Trim();
        var value = settings.Value ?? string.Empty;

        if (settings.Project) return SetProjectSetting(Directory.GetCurrentDirectory(), key, value, settings.Json);

        var (existing, _) = UserConfigStore.Load();
        var config = existing ?? new UserConfig();

        var error = key.Equals("provider.apiKey", StringComparison.OrdinalIgnoreCase)
            ? "API keys are never stored in this file. Set FUSERAFT_API_KEY and run fuseraft keychain --set instead."
            : Apply(config, key, value);

        if (error is not null)
        {
            if (settings.Json) return WireProtocol.WriteError(error);
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(error)}");
            if (SettingsCatalog.Find(key) is null) PrintValidKeys();
            return 1;
        }

        UserConfigStore.Save(config);
        if (settings.Json) return WireProtocol.WriteItem(WireSetting.From(SettingsCatalog.Find(key)!, config));
        var displayValue = string.IsNullOrEmpty(value) ? "[dim](cleared)[/]" : Markup.Escape(value);
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(key)} = {displayValue}  [dim](saved to {Markup.Escape(UserConfigStore.ConfigPath)})[/]");
        return 0;
    }

    // A project's file is committed and can come with a clone, so it takes only the keys ProjectSettings allows, literally.
    internal static int SetProjectSetting(string cwd, string key, string value, bool json)
    {
        int Fail(string error)
        {
            if (json) return WireProtocol.WriteError(error);
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(error)}");
            return 1;
        }
        if (ProjectFileProblem(cwd) is { } fileError) return Fail(fileError);
        var (before, _) = ProjectSettings.Load(cwd);
        var (after, kind, error) = ChangeProjectSetting(before, key, value);
        if (error is not null) return Fail(error);

        var used = SaveProjectSettings(cwd, before, after!);
        var clear = string.IsNullOrEmpty(value);
        if (json)
            return WireProtocol.WriteItem(new WireSetting(key, kind, "A setting for this project only.",
                clear ? null : value, null, null, null, null, true));
        var shown = clear ? "[dim](removed)[/]" : Markup.Escape(value);
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(key)} = {shown}  [dim](saved to {Markup.Escape(ProjectSettings.FileName)})[/]");
        if (!used)
            AnsiConsole.MarkupLine("[yellow]![/] This project's settings aren't approved, so the ones that need approval aren't used. Review them with [bold]fuseraft settings trust[/].");
        return 0;
    }

    /// <summary>Why <paramref name="cwd"/>'s project settings file can't be changed, or null when it can.</summary>
    internal static string? ProjectFileProblem(string cwd)
    {
        if (ProjectSettings.IsGlobalFile(cwd))
            return $"{ProjectSettings.FileName} here is your global settings file. Run without --project, or from the project's directory.";
        var (_, problems) = ProjectSettings.Load(cwd);
        return problems.Count > 0 && File.Exists(Path.Combine(cwd, ProjectSettings.FileName)) ? $"{problems[0]} Fix the file first." : null;
    }

    /// <summary>
    /// Saves <paramref name="after"/> over <paramref name="before"/>; whether the settings that wait for approval are used.
    /// Your own edit to a file you'd approved (or that needed none) stays approved; one you hadn't still needs you to look.
    /// </summary>
    internal static bool SaveProjectSettings(string cwd, ProjectSettings before, ProjectSettings after)
    {
        var yours = !before.NeedsApproval || ProjectApprovals.IsApproved(before);
        after.Save(cwd);
        if (yours && after.NeedsApproval) ProjectApprovals.Approve(cwd, after);
        return yours || !after.NeedsApproval;
    }

    /// <summary>A project setting's value as text, or null when unset; null too for a key a project can't hold.</summary>
    internal static string? ReadProjectSetting(ProjectSettings s, string key)
    {
        static string? List(List<string> items) => items.Count > 0 ? string.Join(",", items) : null;
        if (SettingsCatalog.HeaderName(key) is { } name) return s.Headers.GetValueOrDefault(name);
        return key.ToLowerInvariant() switch
        {
            "provider.modelid"             => s.ModelId,
            "repl.safemode"                => s.SafeMode ? "true" : "false",
            "repl.sandbox"                 => s.Sandbox ?? "path",
            "repl.disabledtools"           => List(s.DisabledTools),
            "subagent.model"               => s.SubagentModel,
            "memory.model"                 => s.MemoryModel,
            "repl.maxturninputtokens"      => s.MaxTurnInputTokens?.ToString(CultureInfo.InvariantCulture),
            "repl.approvalpolicy"          => s.ApprovalPolicy,
            "repl.plugins"                 => List(s.Plugins),
            "security.filesystemdeny"      => List(s.FileSystemDeny),
            "security.shelldeny"           => List(s.ShellDeny),
            "security.denycredentialfiles" => s.DenyCredentialFiles ? "true" : "false",
            _                              => null,
        };
    }

    /// <summary>Every key a project's file takes, without the header ones (<c>provider.headers.&lt;name&gt;</c>).</summary>
    internal static readonly IReadOnlyList<string> ProjectKeys =
    [
        "provider.modelId", "repl.safeMode", "repl.sandbox", "repl.disabledTools", "repl.maxTurnInputTokens", "repl.approvalPolicy",
        "repl.plugins", "subagent.model", "memory.model", "security.fileSystemDeny", "security.shellDeny", "security.denyCredentialFiles",
    ];

    /// <summary><paramref name="before"/> with <paramref name="key"/> set to <paramref name="value"/>, or why it can't be.</summary>
    internal static (ProjectSettings? After, string Kind, string? Error) ChangeProjectSetting(ProjectSettings before, string key, string value)
    {
        static (ProjectSettings?, string, string?) Fail(string error) => (null, "", error);
        key = key.Trim();
        var clear = string.IsNullOrEmpty(value);
        if (SettingsCatalog.HeaderName(key) is { } name)
        {
            if (!clear && ModelHeaders.Check(name, value, allowVariables: false) is { } error) return Fail(error);
            var headers = new Dictionary<string, string>(before.Headers, StringComparer.OrdinalIgnoreCase);
            if (clear) headers.Remove(name); else headers[name] = value;
            return (before with { Headers = headers }, "text", null);
        }
        switch (key.ToLowerInvariant())
        {
            case "provider.modelid":
                if (!clear && ProjectSettings.CheckModel(value) is { } modelError) return Fail(modelError);
                return (before with { ModelId = clear ? null : value.Trim() }, "text", null);
            case "repl.safemode":
                if (!clear && !bool.TryParse(value, out _)) return Fail("repl.safeMode takes true or false.");
                return (before with { SafeMode = !clear && bool.Parse(value) }, "bool", null);
            case "repl.sandbox":
                if (!clear && value is not ("container" or "path")) return Fail("A project's repl.sandbox can only be container (or path, to remove it).");
                return (before with { Sandbox = value == "container" ? "container" : null }, "choice", null);
            case "repl.disabledtools":
                return (before with { DisabledTools = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)] }, "list", null);
            case "subagent.model":
            case "memory.model":
                if (!clear && ProjectSettings.CheckModel(value, key) is { } sideModelError) return Fail(sideModelError);
                return (key.StartsWith("subagent", StringComparison.OrdinalIgnoreCase)
                    ? before with { SubagentModel = clear ? null : value.Trim() }
                    : before with { MemoryModel = clear ? null : value.Trim() }, "text", null);
            case "repl.maxturninputtokens":
                if (!clear && (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap) || cap <= 0))
                    return Fail("repl.maxTurnInputTokens must be a positive whole number.");
                return (before with { MaxTurnInputTokens = clear ? null : int.Parse(value, CultureInfo.InvariantCulture) }, "integer", null);
            case "repl.approvalpolicy":
                if (!clear && (value.Length > 2000 || value.Any(c => char.IsControl(c) && c != '\n')))
                    return Fail("repl.approvalPolicy is longer than 2000 characters, or has a control character in it.");
                return (before with { ApprovalPolicy = clear ? null : value.Trim() }, "text", null);
            case "repl.plugins":
                return (before with { Plugins = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)] }, "list", null);
            case "security.filesystemdeny":
            case "security.shelldeny":
                List<string> patterns = [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
                return (key.Equals("security.shellDeny", StringComparison.OrdinalIgnoreCase)
                    ? before with { ShellDeny = patterns }
                    : before with { FileSystemDeny = patterns }, "list", null);
            case "security.denycredentialfiles":
                if (!clear && !bool.TryParse(value, out _)) return Fail("security.denyCredentialFiles takes true or false.");
                return (before with { DenyCredentialFiles = clear || bool.Parse(value) }, "bool", null);
            default:
                return Fail($"--project sets only {ProjectSettings.Keys} ({SettingsCatalog.HeaderPrefix}<name> for a header).");
        }
    }

    /// <summary>Sets <paramref name="key"/> on <paramref name="config"/>; the error to show, or null once it's set.</summary>
    internal static string? Apply(UserConfig config, string key, string value)
    {
        if (SettingsCatalog.Find(key) is not { } info)
            return $"Unknown setting key: {key}";
        if (SettingsCatalog.HeaderName(key) is { } header)
        {
            if (string.IsNullOrEmpty(value)) return Assign(() => config.Headers.Remove(header));
            return ModelHeaders.Check(header, value, allowVariables: true) ?? Assign(() => config.Headers[header] = value);
        }
        if (CheckTyped(info, value) is { } typeError)
            return typeError;
        if (SettingsCatalog.McpKey(key) is { } mcp)
            return ApplyMcp(config, mcp.Server, mcp.Field, value);

        return key.ToLowerInvariant() switch
        {
            "provider.modelid"         => Assign(() => config.ModelId = value),
            "provider.endpoint"        => Assign(() => config.Endpoint = value),
            "provider.type"            => Assign(() => config.Provider = value),
            "provider.apikeyenvvar"    => Assign(() => config.ApiKeyEnvVar = value),
            "provider.requesttimeoutseconds"    => AssignIntRange(v => config.RequestTimeoutSeconds = v, value, TransportOptions.MinRequestTimeoutSeconds, TransportOptions.MaxRequestTimeoutSeconds),
            "provider.streamidletimeoutseconds" => AssignIntRange(v => config.StreamIdleTimeoutSeconds = v, value, TransportOptions.MinStreamIdleTimeoutSeconds, TransportOptions.MaxStreamIdleTimeoutSeconds),
            "provider.maxretries"      => AssignIntRange(v => config.MaxRetries = v, value, 0, TransportOptions.MaxRetriesLimit),
            "provider.ollamacontextlength" => AssignIntRange(v => config.OllamaContextLength = v, value, TransportOptions.MinOllamaContextLength, TransportOptions.MaxOllamaContextLength),

            "provider.reasoningeffort" => CheckEffort(value) ?? Assign(() => config.ReasoningEffort = Blank(value)?.Trim().ToLowerInvariant()),

            "sampling.temperature"     => AssignNullableDouble(v => config.Sampling.Temperature = v, value),
            "sampling.topp"            => AssignNullableDouble(v => config.Sampling.TopP = v, value),
            "sampling.seed"            => AssignNullableLong(v => config.Sampling.Seed = v, value),
            "sampling.maxoutputtokens" => AssignNullableInt(v => config.Sampling.MaxOutputTokens = v, value),

            "repl.contextbudget"       => AssignNullableInt(v => config.Repl.ContextBudget = v, value),
            "repl.theme"               => Assign(() => config.Repl.Theme = string.IsNullOrWhiteSpace(value) ? null : value.Trim()),
            "repl.dock"                => string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is "top" or "bottom"
                ? Assign(() => config.Repl.Dock = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant())
                : "repl.dock must be top or bottom.",
            "repl.bell"                => AssignBool(v => config.Repl.Bell = v, value),
            "repl.margin"              => AssignIntRange(v => config.Repl.Margin = v, value, 0, fuseraft.Cli.Tui.ReplTui.MaxMargin),
            "repl.showreasoning"       => AssignBool(v => config.Repl.ShowReasoning = v, value),
            "repl.tips"                => AssignBool(v => config.Repl.Tips = v, value),
            "repl.persistreasoning"    => AssignBool(v => config.Repl.PersistReasoning = v, value),
            "repl.savechats"           => AssignBool(v => config.Repl.SaveChats = v ? null : false, value),
            "repl.keepchatsdays"       => AssignIntRange(v => config.Repl.KeepChatsDays = v, value, 1, 3650),
            "repl.autotitle"           => AssignBool(v => config.Repl.AutoTitle = v, value),
            "repl.editormode"          => string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is "emacs" or "vim"
                ? Assign(() => config.Repl.EditorMode = string.IsNullOrWhiteSpace(value) || value.Trim().Equals("emacs", StringComparison.OrdinalIgnoreCase) ? null : "vim")
                : "repl.editorMode must be emacs or vim.",
            "repl.outputstyle"         => Assign(() => config.Repl.OutputStyle = string.IsNullOrWhiteSpace(value) || value.Trim().Equals("default", StringComparison.OrdinalIgnoreCase) ? null : value.Trim().ToLowerInvariant()),
            "repl.approvalpolicy"      => Assign(() => config.Repl.ApprovalPolicy =
                string.IsNullOrWhiteSpace(value) || value.Trim().Equals("off", StringComparison.OrdinalIgnoreCase) ? null : value.Trim()),
            "repl.defertools"          => AssignIntRange(v => config.Repl.DeferTools = v, value, 0, 10_000),
            "repl.nobanner"            => AssignBool(v => config.Repl.NoBanner = v, value),
            "repl.verbose"             => AssignBool(v => config.Repl.Verbose = v, value),
            "repl.safemode"            => AssignBool(v => config.Repl.SafeModeDefault = v, value),
            "repl.yolo"                => AssignBool(v => config.Repl.Yolo = v, value),
            "repl.sandbox"             => string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is "path" or "container" or "os"
                ? Assign(() => config.Repl.Sandbox = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant())
                : "repl.sandbox must be path, os or container.",
            "repl.sandboximage"        => Assign(() => config.Repl.SandboxImage = string.IsNullOrWhiteSpace(value) ? null : value.Trim()),
            "repl.sandboxnetwork"      => AssignBool(v => config.Repl.SandboxNetwork = v, value),
            "repl.sandboxruntime"      => string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is "podman" or "docker"
                ? Assign(() => config.Repl.SandboxRuntime = string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant())
                : "repl.sandboxRuntime must be podman or docker.",
            "repl.autocompact"         => AssignBool(v => config.Repl.AutoCompact = v, value),
            "repl.resumereplayturns"   => AssignNonNegativeInt(v => config.Repl.ResumeReplayTurns = v, value),
            "repl.hitlautoapprovereadonly" => AssignBool(v => config.Repl.HitlAutoApproveReadOnly = v, value),
            "repl.autocompactthreshold"      => AssignDoubleRange(v => config.Repl.AutoCompactThreshold = v, value, ReplLimits.AutoCompactThresholdMin, ReplLimits.AutoCompactThresholdMax),
            "repl.compactpreservetailratio"  => AssignDoubleRange(v => config.Repl.CompactPreserveTailRatio = v, value, ReplLimits.PreserveTailRatioMin, ReplLimits.PreserveTailRatioMax),
            "repl.maxconsecutivetoolfailures" => AssignIntRange(v => config.Repl.MaxConsecutiveToolFailures = v, value, ReplLimits.ToolFailuresMin, ReplLimits.ToolFailuresMax),
            "repl.maxidenticaltoolcalls"     => AssignIntRange(v => config.Repl.MaxIdenticalToolCalls = v, value, ReplLimits.IdenticalCallsMin, ReplLimits.IdenticalCallsMax),
            "repl.warnidenticaltoolcalls"    => AssignIntRange(v => config.Repl.WarnIdenticalToolCalls = v, value, ReplLimits.WarnIdenticalCallsMin, ReplLimits.IdenticalCallsMax - 1),
            "repl.maxstreamretries"          => AssignIntRange(v => config.Repl.MaxStreamRetries = v, value, 0, ReplLimits.StreamRetriesMax),
            "repl.maxtodonudges"             => AssignIntRange(v => config.Repl.MaxTodoNudges = v, value, 0, ReplLimits.TodoNudgesMax),
            "repl.maxturninputtokens"        => AssignIntRange(v => config.Repl.MaxTurnInputTokens = v, value, ReplLimits.TurnInputTokensMin, ReplLimits.TurnInputTokensMax),
            "repl.plugins"             => Assign(() => config.Repl.Plugins = value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList()),
            "repl.statusline"          => Assign(() => config.Repl.StatusLine = string.IsNullOrWhiteSpace(value) ? null : value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList()),
            "repl.disabledtools"       => Assign(() => config.Repl.DisabledTools = value
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList()),

            "websearch.provider"       => Assign(() => UpdateWebSearch(config, w => w with { Provider = Blank(value)?.Trim().ToLowerInvariant() is { } v && v != WebSearchConfig.Auto ? v : null })),
            "websearch.url"            => Assign(() => UpdateWebSearch(config, w => w with { Url = Blank(value)?.Trim() })),
            "browser.executable"       => Assign(() => UpdateBrowser(config, b => b with { Executable = Blank(value)?.Trim() })),
            "browser.allowlocalhost"   => string.IsNullOrWhiteSpace(value) ? Assign(() => UpdateBrowser(config, b => b with { AllowLocalhost = null }))
                                          : AssignBool(v => UpdateBrowser(config, b => b with { AllowLocalhost = v ? true : null }), value),
            "browser.headed"           => string.IsNullOrWhiteSpace(value) ? Assign(() => UpdateBrowser(config, b => b with { Headed = null }))
                                          : AssignBool(v => UpdateBrowser(config, b => b with { Headed = v ? true : null }), value),
            "shell.inheritenv"         => Assign(() => UpdateShell(config, s => s with { InheritEnv = Blank(value)?.Trim().ToLowerInvariant() is { } v && v != ShellConfig.InheritAll ? v : null })),
            "shell.excludeenv"         => Assign(() => UpdateShell(config, s => s with { ExcludeEnv = SplitList(value) is { Count: > 0 } l ? l : null })),
            "shell.excludesecretenv"   => AssignBool(v => UpdateShell(config, s => s with { ExcludeSecretEnv = v ? true : null }), value),

            "goal.maxiterations"       => AssignIntRange(v => UpdateGoal(config, g => g with { MaxIterations = v }), value, 1, ReplGoal.MaxMaxIterations),
            "goal.maxtokenbudget"      => AssignIntRange(v => UpdateGoal(config, g => g with { MaxTokenBudget = v }), value, 1_000, int.MaxValue),
            "goal.judgemodel"          => Assign(() => UpdateGoal(config, g => g with { JudgeModel = Blank(value)?.Trim() })),
            "instructions.filenames"   => SplitList(value).Select(InstructionsConfig.FileNameProblem).FirstOrDefault(p => p is not null)
                                          ?? Assign(() => UpdateInstructions(config, i => i with
                                             {
                                                 FileNames = SplitList(value) is { Count: > 0 } names && !(names.Count == 1 && names[0] == InstructionsConfig.DefaultFileName) ? names : null,
                                             })),
            "instructions.maxbytes"    => AssignIntRange(v => UpdateInstructions(config, i => i with { MaxBytes = v }), value, 1024, 1_048_576),
            "instructions.text"        => Assign(() => UpdateInstructions(config, i => i with { Text = Blank(value)?.Trim() })),

            "telemetry.otlpendpoint"   => Assign(() => config.Telemetry = string.IsNullOrWhiteSpace(value)
                ? null
                : (config.Telemetry ?? new TelemetryConfig()) with { OtlpEndpoint = value }),
            "telemetry.servicename"    => config.Telemetry is null
                ? "telemetry.serviceName requires telemetry.otlpEndpoint to be set first."
                : Assign(() => config.Telemetry = config.Telemetry with { ServiceName = string.IsNullOrWhiteSpace(value) ? null : value }),

            "skillcuration.enabled"    => AssignBool(v => config.SkillCuration = (config.SkillCuration ?? new SkillCurationConfig()) with { Enabled = v }, value),
            "context.policy"           => string.IsNullOrWhiteSpace(value) || value.Trim().ToLowerInvariant() is ContextConfig.Adaptive or ContextConfig.Fixed
                ? Assign(() => config.Context = string.IsNullOrWhiteSpace(value) ? null : (config.Context ?? new ContextConfig()) with { Policy = value.Trim().ToLowerInvariant() })
                : "context.policy must be adaptive or fixed.",
            "files.trackedfiles"       => AssignIntRange(v => config.Files = (config.Files ?? new FilesConfig()) with { TrackedFiles = v }, value, 0, FilesConfig.MaxTrackedFiles),
            "skills.searchdepth"       => AssignIntRange(v => config.Skills = (config.Skills ?? new SkillsConfig()) with { SearchDepth = v }, value, 1, SkillsConfig.MaxSearchDepth),

            "memory.autosave"          => AssignBool(v => UpdateMemory(config, m => m with { AutoSave = v }), value),
            "memory.model"             => Assign(() => UpdateMemory(config, m => m with { Model = Blank(value) })),
            "memory.provider"          => Assign(() => UpdateMemory(config, m => m with { Provider = Blank(value) })),
            "memory.endpoint"          => Assign(() => UpdateMemory(config, m => m with { Endpoint = Blank(value) })),
            "memory.apikeyenvvar"      => Assign(() => UpdateMemory(config, m => m with { ApiKeyEnvVar = Blank(value) })),
            "subagent.model"           => Assign(() => UpdateSubagent(config, m => m with { Model = Blank(value) })),
            "subagent.provider"        => Assign(() => UpdateSubagent(config, m => m with { Provider = Blank(value) })),
            "subagent.endpoint"        => Assign(() => UpdateSubagent(config, m => m with { Endpoint = Blank(value) })),
            "subagent.apikeyenvvar"    => Assign(() => UpdateSubagent(config, m => m with { ApiKeyEnvVar = Blank(value) })),
            "subagent.exploremaxiterations"  => AssignIterationCap(v => UpdateSubagent(config, m => m with { ExploreMaxIterations = v }), value),
            "subagent.delegatemaxiterations" => AssignIterationCap(v => UpdateSubagent(config, m => m with { DelegateMaxIterations = v }), value),
            "subagent.reasoningeffort"        => CheckEffort(value) ?? Assign(() => UpdateSubagent(config, m => m with { ReasoningEffort = Blank(value)?.Trim().ToLowerInvariant() })),
            "subagent.maxparallelexplores"    => AssignIntRange(v => UpdateSubagent(config, m => m with { MaxParallelExplores = v }), value, 1, SubagentPlugin.MaxParallelExploresLimit),
            "subagent.exploretimeoutminutes"  => AssignIntRange(v => UpdateSubagent(config, m => m with { ExploreTimeoutMinutes = v }), value, 1, SubagentConfig.MaxTimeoutMinutes),
            "subagent.locatetimeoutminutes"   => AssignIntRange(v => UpdateSubagent(config, m => m with { LocateTimeoutMinutes = v }), value, 1, SubagentConfig.MaxTimeoutMinutes),
            "subagent.delegatetimeoutminutes" => AssignIntRange(v => UpdateSubagent(config, m => m with { DelegateTimeoutMinutes = v }), value, 1, SubagentConfig.MaxTimeoutMinutes),

            _ => $"Unknown setting key: {key}",
        };
    }

    // The catalog's range and choices hold for every key, so a client showing them can rely on them.
    private static string? CheckTyped(SettingInfo info, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return info.Clearable ? null : $"{info.Key} can't be cleared; set it to {info.Default ?? "a value"} instead.";
        var v = raw.Trim();
        switch (info.Kind)
        {
            case SettingKind.Integer when !long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || OutOfRange(info, n):
                return $"Expected an integer{RangeText(info)}, got '{raw}'.";
            case SettingKind.Number when !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || OutOfRange(info, d):
                return $"Expected a number{RangeText(info)}, got '{raw}'.";
            case SettingKind.Choice when info.Choices is { } choices && !choices.Contains(v, StringComparer.OrdinalIgnoreCase):
                return $"{info.Key} must be one of: {string.Join(", ", choices)}.";
            default:
                return null;
        }
    }

    private static bool OutOfRange(SettingInfo info, double v) => v < info.Min || v > info.Max;

    private static string RangeText(SettingInfo info) => (info.Min, info.Max) switch
    {
        ({ } min, { } max) => $" from {Fmt(min)} to {Fmt(max)}",
        ({ } min, null)    => $" >= {Fmt(min)}",
        (null, { } max)    => $" <= {Fmt(max)}",
        _                  => "",
    };

    private static string Fmt(double v) => v.ToString(CultureInfo.InvariantCulture);

    private static string? Assign(Action assign)
    {
        assign();
        return null;
    }

    private static string? AssignBool(Action<bool> assign, string raw)
    {
        if (!bool.TryParse(raw, out var v))
            return $"Expected true/false, got '{raw}'.";
        assign(v);
        return null;
    }

    private static string? AssignNonNegativeInt(Action<int> assign, string raw)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < 0)
            return $"Expected an integer >= 0, got '{raw}'.";
        assign(v);
        return null;
    }

    private static string? Blank(string v) => string.IsNullOrWhiteSpace(v) ? null : v;

    // Drops the whole section once its last field is cleared, so an emptied section doesn't linger in the file.
    private static void UpdateMemory(UserConfig c, Func<MemoryExtractionConfig, MemoryExtractionConfig> update)
    {
        var updated = update(c.Memory ?? new MemoryExtractionConfig());
        c.Memory = updated.IsEmpty ? null : updated;
    }

    private static void UpdateBrowser(UserConfig c, Func<BrowserConfig, BrowserConfig> update)
    {
        var updated = update(c.Browser ?? new BrowserConfig());
        c.Browser = updated.IsEmpty ? null : updated;
    }

    private static void UpdateWebSearch(UserConfig c, Func<WebSearchConfig, WebSearchConfig> update)
    {
        var updated = update(c.WebSearch ?? new WebSearchConfig());
        c.WebSearch = updated.IsEmpty ? null : updated;
    }

    private static void UpdateShell(UserConfig c, Func<ShellConfig, ShellConfig> update)
    {
        var updated = update(c.Shell ?? new ShellConfig());
        c.Shell = updated.IsEmpty ? null : updated;
    }

    private static void UpdateGoal(UserConfig c, Func<GoalConfig, GoalConfig> update)
    {
        var updated = update(c.Goal ?? new GoalConfig());
        c.Goal = updated.IsEmpty ? null : updated;
    }

    private static string? ApplyMcp(UserConfig config, string name, string field, string value)
    {
        var index = config.McpServers.FindIndex(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return $"No saved MCP server named '{name}'. A server added with /mcp add, or in mcpServers in settings.json, can be changed.";
        var server = config.McpServers[index];
        if (field == "enabled" && !bool.TryParse(value.Trim(), out _))
            return $"Expected true/false, got '{value}'.";
        string? error = null;
        server = field switch
        {
            "enabled"       => server with { Enabled = bool.Parse(value.Trim()) ? null : false },
            "enabledTools"  => server with { EnabledTools  = string.IsNullOrWhiteSpace(value) ? null : SplitList(value) },
            "disabledTools" => server with { DisabledTools = string.IsNullOrWhiteSpace(value) ? null : SplitList(value) },
            "startupTimeoutSeconds" => server with { StartupTimeoutSeconds = Seconds(value) },
            _               => server with { ToolTimeoutSeconds = Seconds(value) },
        };
        if (error is not null) return error;
        config.McpServers[index] = server;
        return null;

        int? Seconds(string raw)
        {
            int? result = null;
            error = AssignIntRange(v => result = v, raw, 1, McpServerConfig.MaxTimeoutSeconds);
            return result;
        }
    }

    private static void UpdateInstructions(UserConfig c, Func<InstructionsConfig, InstructionsConfig> update)
    {
        var updated = update(c.Instructions ?? new InstructionsConfig());
        c.Instructions = updated.IsEmpty ? null : updated;
    }

    private static List<string> SplitList(string value) =>
        [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase)];

    // Which efforts a model takes is the provider's business, so only the shape is checked, as /reasoning does.
    private static string? CheckEffort(string value) =>
        string.IsNullOrWhiteSpace(value) || System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), "^[A-Za-z][A-Za-z0-9_-]{0,31}$")
            ? null
            : $"Expected one word such as low, medium, high or xhigh, got '{value}'.";

    private static void UpdateSubagent(UserConfig c, Func<SubagentConfig, SubagentConfig> update)
    {
        var updated = update(c.Subagent ?? new SubagentConfig());
        c.Subagent = updated.IsEmpty ? null : updated;
    }

    private static string? AssignIterationCap(Action<int?> assign, string raw) =>
        AssignIntRange(assign, raw, 1, SubagentDefinitionLoader.MaxIterationsCeiling);

    private static string? AssignIntRange(Action<int?> assign, string raw, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) { assign(null); return null; }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < min || v > max)
            return $"Expected an integer from {min} to {max}, got '{raw}'.";
        assign(v);
        return null;
    }

    private static string? AssignDoubleRange(Action<double?> assign, string raw, double min, double max)
    {
        if (string.IsNullOrWhiteSpace(raw)) { assign(null); return null; }
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < min || v > max)
            return $"Expected a number from {min.ToString(CultureInfo.InvariantCulture)} to {max.ToString(CultureInfo.InvariantCulture)}, got '{raw}'.";
        assign(v);
        return null;
    }

    private static string? AssignNullableInt(Action<int?> assign, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) { assign(null); return null; }
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            return $"Expected an integer, got '{raw}'.";
        assign(v);
        return null;
    }

    private static string? AssignNullableLong(Action<long?> assign, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) { assign(null); return null; }
        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            return $"Expected an integer, got '{raw}'.";
        assign(v);
        return null;
    }

    private static string? AssignNullableDouble(Action<double?> assign, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) { assign(null); return null; }
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            return $"Expected a number, got '{raw}'.";
        assign(v);
        return null;
    }

    private static void PrintValidKeys()
    {
        AnsiConsole.MarkupLine("[dim]Valid keys:[/]");
        foreach (var info in SettingsCatalog.All.Append(SettingsCatalog.Header("<name>")))
        {
            var hints = new List<string>();
            if (info.Kind == SettingKind.Bool) hints.Add("true/false");
            if (info.Choices is { } choices) hints.Add(string.Join(" or ", choices));
            if (RangeText(info) is { Length: > 0 } range) hints.Add(range.Trim());
            if (info.Default is { } d) hints.Add($"default {d}");
            if (info.Clearable) hints.Add("\"\" to reset");
            var hint = hints.Count > 0 ? $" ({string.Join("; ", hints)})" : "";
            AnsiConsole.MarkupLine($"  [bold]{Markup.Escape(info.Key),-34}[/] [dim]{Markup.Escape(info.Description + hint)}[/]");
        }
    }
}
