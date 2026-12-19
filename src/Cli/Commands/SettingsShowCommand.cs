using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Context;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Storage;

namespace fuseraft.Cli.Commands;

public sealed class SettingsShowSettings : CommandSettings
{
    [CommandOption("--json")]
    [Description("Print every setting with its value, default and type as one JSON object (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary>
/// Pretty-prints the global <c>~/.fuseraft/settings.json</c> file (provider, sampling, REPL, memory, subagent,
/// telemetry, skill, and MCP server sections) — the global counterpart to <see cref="ShowConfigCommand"/>,
/// which renders a project's <c>orchestration.yaml</c> instead.
/// </summary>
public sealed class SettingsShowCommand : AsyncCommand<SettingsShowSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, SettingsShowSettings settings, CancellationToken cancellationToken)
    {
        var (config, _) = UserConfigStore.Load();
        if (settings.Json)
        {
            var current = config ?? new UserConfig();
            return WireProtocol.WriteList(SettingsCatalog.AllFor(current).Select(s => WireSetting.From(s, current)));
        }
        if (config is null)
        {
            AnsiConsole.MarkupLine($"[yellow]No global config yet at[/] [bold]{Markup.Escape(UserConfigStore.ConfigPath)}[/][yellow].[/]");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]fuseraft repl[/] [dim](which walks you through[/] [bold]/provider setup[/][dim]), or[/] [bold]fuseraft settings set <key> <value>[/] [dim]to create one.[/]");
            return 0;
        }

        var keyStore  = ApiKeyStoreFactory.Create();
        var keyFor    = ProviderKeys.Origin(KeyStorePersistence.EndpointOf(config));
        var storedKey = await ProviderKeys.RetrieveAsync(keyStore, KeyStorePersistence.EndpointOf(config), adoptLegacy: true);

        // Keys match `fuseraft settings set` so any row can be copied straight into it; rows without a
        // section prefix (API key, MCP servers, ...) aren't settable that way.
        var table = new Table().Border(TableBorder.None).HideHeaders()
            .AddColumn(new TableColumn("Key").PadLeft(2).PadRight(3))
            .AddColumn(new TableColumn("Value"));

        void Section(string title)
        {
            if (table.Rows.Count > 0) table.AddEmptyRow();
            table.AddRow(new Markup($"[bold]{Markup.Escape(title)}[/]"), Text.Empty);
        }
        void Row(string key, string value)
        {
            var dot = key.IndexOf('.');
            var keyMarkup = dot < 0
                ? Markup.Escape(key)
                : $"[dim]{Markup.Escape(key[..(dot + 1)])}[/]{Markup.Escape(key[(dot + 1)..])}";
            table.AddRow(new Markup("  " + keyMarkup), new Markup(value));
        }

        static string Str(string? v, string fallback) => string.IsNullOrEmpty(v) ? Dim(fallback) : Markup.Escape(v);
        static string Default(string shown) => Dim($"{shown} (default)");
        static string Dim(string text) => $"[dim]{Markup.Escape(text)}[/]";
        static string OnOff(bool on) => on ? "[green]on[/]" : "[dim]off[/]";
        string Tuned<T>(T? set, T fallback, Func<T, string> format) where T : struct =>
            set is { } v ? Markup.Escape(format(v)) : Default(format(fallback));

        Section("Provider");
        Row("provider.modelId",      Str(config.ModelId, "(none)"));
        Row("provider.endpoint",     Str(config.Endpoint, "(auto-detected)"));
        Row("provider.type",         Str(config.Provider, "(auto-detected)"));
        Row("provider.apiKeyEnvVar", Str(config.ApiKeyEnvVar, "(none)"));
        Row("API key", string.IsNullOrEmpty(storedKey)
            ? Dim("not stored — read from the environment, if set")
            : $"[green]stored[/] [dim]for {Markup.Escape(keyFor)} in {Markup.Escape(keyStore.StoreName)}[/]");
        Row("provider.requestTimeoutSeconds",    Tuned(config.RequestTimeoutSeconds,    TransportOptions.DefaultRequestTimeoutSeconds,    v => $"{v}s"));
        Row("provider.streamIdleTimeoutSeconds", Tuned(config.StreamIdleTimeoutSeconds, TransportOptions.DefaultStreamIdleTimeoutSeconds, v => $"{v}s"));
        Row("provider.maxRetries",               Tuned(config.MaxRetries,               TransportOptions.DefaultMaxRetries,               v => v.ToString()));
        Row("provider.ollamaContextLength",      config.OllamaContextLength?.ToString() ?? Dim("(from the model, up to 32768)"));
        foreach (var (name, value) in config.Headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            Row(SettingsCatalog.HeaderPrefix + name, Markup.Escape(value));
        Section("Sampling");
        Row("sampling.temperature",     config.Sampling.Temperature?.ToString("0.00") ?? Dim("(provider default)"));
        Row("sampling.topP",            config.Sampling.TopP?.ToString("0.00")        ?? Dim("(provider default)"));
        Row("sampling.seed",            config.Sampling.Seed?.ToString()              ?? Dim("(provider default)"));
        Row("sampling.maxOutputTokens", config.Sampling.MaxOutputTokens?.ToString()   ?? Dim("(provider default)"));

        var repl   = config.Repl;
        var limits = ReplLimits.From(repl);
        Section("REPL");
        Row("repl.contextBudget",  repl.ContextBudget?.ToString() ?? Dim("(heuristic)"));
        Row("repl.theme",          repl.Theme is null ? Dim("default") : Markup.Escape(repl.Theme));
        Row("repl.dock",           repl.Dock is null ? Default("bottom") : Markup.Escape(repl.Dock));
        Row("repl.margin",         repl.Margin is { } margin ? margin.ToString() : Default("2"));
        Row("repl.bell",           OnOff(repl.Bell ?? true));
        Row("repl.autoTitle",      OnOff(repl.AutoTitle ?? true));
        Row("repl.noBanner",       OnOff(repl.NoBanner));
        Row("repl.verbose",        OnOff(repl.Verbose));
        Row("repl.safeMode",       OnOff(repl.SafeModeDefault));
        Row("repl.yolo",           repl.Yolo ? "[yellow]on[/] [dim](no HITL, no sandbox)[/]" : OnOff(false));
        Row("repl.sandbox",        repl.Sandbox is null ? Default("path") : Markup.Escape(repl.Sandbox));
        Row("repl.sandboxImage",   repl.SandboxImage is null ? Dim("(dev container image, or a general one)") : Markup.Escape(repl.SandboxImage));
        Row("repl.sandboxNetwork", OnOff(repl.SandboxNetwork ?? false));
        Row("repl.sandboxRuntime", repl.SandboxRuntime is null ? Dim("(podman, else docker)") : Markup.Escape(repl.SandboxRuntime));
        Row("repl.hitlAutoApproveReadOnly", OnOff(repl.HitlAutoApproveReadOnly));
        Row("repl.approvalPolicy", repl.ApprovalPolicy is { } policy ? Markup.Escape(policy) : OnOff(false));
        Row("repl.deferTools", repl.DeferTools switch
        {
            null => Dim($"(default: past {fuseraft.Infrastructure.Tools.DeferredTools.DefaultThreshold} MCP tools)"),
            0    => OnOff(false),
            var n => $"past {n} MCP tools",
        });
        Row("repl.autoCompact",    OnOff(repl.AutoCompact));
        Row("repl.autoCompactThreshold",       Tuned(repl.AutoCompactThreshold,       limits.AutoCompactThreshold,       v => v.ToString("0.00")));
        Row("repl.compactPreserveTailRatio",   Tuned(repl.CompactPreserveTailRatio,   limits.PreserveTailRatio,          v => v.ToString("0.00")));
        Row("repl.maxConsecutiveToolFailures", Tuned(repl.MaxConsecutiveToolFailures, limits.MaxConsecutiveToolFailures, v => v.ToString()));
        Row("repl.maxIdenticalToolCalls",      Tuned(repl.MaxIdenticalToolCalls,      limits.MaxIdenticalToolCalls,      v => v.ToString()));
        Row("repl.warnIdenticalToolCalls",     Tuned(repl.WarnIdenticalToolCalls,     limits.WarnIdenticalToolCalls,     v => v.ToString()));
        Row("repl.maxStreamRetries",           Tuned(repl.MaxStreamRetries,           limits.MaxStreamRetries,           v => v.ToString()));
        Row("repl.maxTodoNudges",              Tuned(repl.MaxTodoNudges,              limits.MaxTodoNudges,              v => v.ToString()));
        Row("repl.maxTurnInputTokens",         Tuned(repl.MaxTurnInputTokens,         limits.MaxTurnInputTokens,         v => v.ToString("N0")));
        Row("repl.resumeReplayTurns", repl.ResumeReplayTurns > 0
            ? $"last {repl.ResumeReplayTurns} turn{(repl.ResumeReplayTurns == 1 ? "" : "s")}"
            : OnOff(false));
        Row("repl.plugins", repl.Plugins.Count > 0 ? Markup.Escape(string.Join(", ", repl.Plugins)) : Dim("(none)"));
        Row("repl.disabledTools", repl.DisabledTools.Count > 0 ? Markup.Escape(string.Join(", ", repl.DisabledTools)) : Dim("(none)"));

        string Conn(string? provider, string? endpoint, string? keyVar) =>
            string.Join(", ", new[] { provider, endpoint, keyVar is null ? null : $"key from {keyVar}" }
                .Where(v => !string.IsNullOrEmpty(v)).Select(v => Markup.Escape(v!))) is { Length: > 0 } c
                ? c : Dim("(auto-detected, else main provider)");

        var memory = config.Memory;
        Section("Memory");
        Row("memory.autoSave", OnOff(memory?.AutoSave == true));
        Row("memory.model",    Str(memory?.Model, "(main chat model)"));
        Row("connection",      Conn(memory?.Provider, memory?.Endpoint, memory?.ApiKeyEnvVar));

        var sub = config.Subagent;
        Section("Subagents");
        Row("subagent.model", Str(sub?.Model, "(main chat model)"));
        Row("connection",     Conn(sub?.Provider, sub?.Endpoint, sub?.ApiKeyEnvVar));
        Row("subagent.exploreMaxIterations",   Tuned(sub?.ExploreMaxIterations,   20, v => $"{v} rounds"));
        Row("subagent.delegateMaxIterations",  Tuned(sub?.DelegateMaxIterations,  40, v => $"{v} rounds"));
        Row("subagent.exploreTimeoutMinutes",  Tuned(sub?.ExploreTimeoutMinutes,  8,  v => $"{v} min"));
        Row("subagent.locateTimeoutMinutes",   Tuned(sub?.LocateTimeoutMinutes,   2,  v => $"{v} min"));
        Row("subagent.delegateTimeoutMinutes", Tuned(sub?.DelegateTimeoutMinutes, 15, v => $"{v} min"));

        Section("Telemetry");
        if (config.Telemetry is { } tel)
        {
            Row("telemetry.otlpEndpoint", Markup.Escape(tel.OtlpEndpoint));
            Row("telemetry.serviceName",  Str(tel.ServiceName, "(orchestration name)"));
        }
        else
        {
            Row("telemetry.otlpEndpoint", Dim("(none — telemetry off)"));
        }

        var sc = config.SkillCuration;
        Section("Files");
        Row("files.trackedFiles", (config.Files?.TrackedFiles ?? FilesConfig.DefaultTrackedFiles) is > 0 and var tracked
            ? $"{tracked} files" + (config.Files?.TrackedFiles is null ? Dim(" (default)") : "")
            : OnOff(false));

        Section("Context");
        Row("context.policy", (config.Context?.Policy ?? ContextConfig.Adaptive) + (config.Context?.Policy is null ? Dim(" (default)") : ""));

        Section("Skills");
        Row("skills.searchDepth",    Tuned(config.Skills?.SearchDepth, SkillsConfig.DefaultSearchDepth, v => v.ToString()));
        Row("skillCuration.enabled", OnOff(sc?.Enabled == true));
        Row("curation min turns",    (sc?.MinTurns ?? 5).ToString());
        Row("curation model",        Str(sc?.Model, "(first agent's model)"));

        Section("MCP servers");
        Row("servers", config.McpServers.Count > 0
            ? Markup.Escape(string.Join(", ", config.McpServers.Select(s => s.Name)))
            : Dim("(none — add with /mcp add in the REPL)"));

        AnsiConsole.Write(new Rule($"[bold]Global config[/] [dim]{Markup.Escape(UserConfigStore.ConfigPath)}[/]").LeftJustified());
        AnsiConsole.WriteLine();
        var project = ProjectSettings.Session(Directory.GetCurrentDirectory());
        if (!project.File.IsEmpty || project.Warnings.Count > 0)
        {
            Section($"This project ({ProjectSettings.FileName})");
            var mark = project.Approved ? "" : " [dim](not approved: fuseraft settings trust)[/]";
            foreach (var line in project.File.ApprovalLines())
            {
                var at = line.IndexOf(" = ", StringComparison.Ordinal);
                Row(line[..at], Markup.Escape(line[(at + 3)..]) + mark);
            }
            foreach (var line in project.File.RestrictionLines())
            {
                var at = line.IndexOf(" = ", StringComparison.Ordinal);
                Row(line[..at], Markup.Escape(line[(at + 3)..]));
            }
            foreach (var warning in project.Warnings.Where(w => !w.Contains("settings trust")))
                Row("problem", $"[yellow]{Markup.Escape(warning)}[/]");
        }
        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]Change a value with[/] fuseraft settings set <key> <value>[dim]; pass \"\" to reset it. Run[/] fuseraft settings set [dim]alone to list every key.[/]");
        return 0;
    }
}
