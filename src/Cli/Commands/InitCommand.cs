using System.ComponentModel;
using fuseraft.Cli.Protocol;
using fuseraft.Cli.Templates;
using fuseraft.Infrastructure;
using Spectre.Console;
using Spectre.Console.Cli;

namespace fuseraft.Cli.Commands;

public sealed class InitSettings : CommandSettings
{
    [CommandArgument(0, "[output]")]
    [Description("Path to write the generated team file (default: .fuseraft/config/orchestration.yaml).")]
    public string? OutputPath { get; set; }

    [CommandOption("-t|--template")]
    [Description("Template name (see --list-templates), or the path to a template folder or a team file.")]
    public string? Template { get; set; }

    [CommandOption("-m|--model")]
    [Description("Model ID for the {{model}} variable (auto-detected from API keys when omitted).")]
    public string? Model { get; set; }

    [CommandOption("-e|--endpoint")]
    [Description("Provider API endpoint URL for the {{endpoint}} variable (auto-detected from ~/.fuseraft/config when omitted).")]
    public string? Endpoint { get; set; }

    [CommandOption("--var")]
    [Description("Set a template variable: --var name=value. Repeat for each variable.")]
    public string[] Vars { get; set; } = [];

    [CommandOption("--no-interactive")]
    [Description("Skip prompts and generate with the supplied options and defaults.")]
    public bool NoInteractive { get; set; }

    [CommandOption("--no-boilerplate")]
    [Description("Skip architecture.yaml and knowledge/lifecycle.yaml — for small or single-purpose projects that won't use `fuseraft arch check` or `fuseraft knowledge gc`.")]
    public bool NoBoilerplate { get; set; }

    [CommandOption("-f|--force")]
    [Description("Overwrite the team file and every file the template writes without prompting, even if they already exist.")]
    public bool Force { get; set; }

    [CommandOption("--list-templates")]
    [Description("List the templates (built-in, yours and this project's) and exit.")]
    public bool ListTemplates { get; set; }

    [CommandOption("--json")]
    [Description("Print one JSON object to stdout naming the files written, or the template list with --list-templates (see docs/protocol.md). Implies --no-interactive.")]
    public bool Json { get; set; }
}

/// <summary>
/// Writes a ready-to-run team file from a template, chosen in a short wizard or with flags for
/// scripted and CI use. Templates come from <see cref="TemplateCatalog"/>; see docs/templates.md.
/// </summary>
public sealed class InitCommand : AsyncCommand<InitSettings>
{
    private static readonly (string EnvVar, string Model)[] ProviderDefaults =
    [
        ("OPENAI_API_KEY",    "gpt-4o"),
        ("ANTHROPIC_API_KEY", "claude-sonnet-4-6"),
        ("XAI_API_KEY",       "grok-4.3"),
        ("GOOGLE_AI_API_KEY", "gemini-2.5-flash"),
        ("MISTRAL_API_KEY",   "mistral-medium-latest"),
        ("DEEPSEEK_API_KEY",  "deepseek-chat"),
    ];

    private string? _error;
    private WireInitResult? _result;

    public override async Task<int> ExecuteAsync(
        CommandContext context, InitSettings settings, CancellationToken cancellationToken)
    {
        var catalog = TemplateCatalog.Discover(Directory.GetCurrentDirectory());

        if (settings.ListTemplates)
            return settings.Json
                ? WireProtocol.WriteList(catalog.Templates.Select(WireTemplate.From))
                : TemplatesCommands.PrintTemplates(catalog);

        if (!settings.Json)
            return await GenerateAsync(settings, catalog, cancellationToken);

        settings.NoInteractive = true;
        var console = AnsiConsole.Console;
        AnsiConsole.Console = WireProtocol.StderrConsole;
        int exit;
        try { exit = await GenerateAsync(settings, catalog, cancellationToken); }
        finally { AnsiConsole.Console = console; }

        return exit == 0 && _result is not null
            ? WireProtocol.WriteItem(_result)
            : WireProtocol.WriteError(_error ?? "fuseraft init failed.");
    }

    private async Task<int> GenerateAsync(InitSettings settings, TemplateCatalog catalog, CancellationToken cancellationToken)
    {
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[bold]fuseraft config generator[/]");
        AnsiConsole.MarkupLine("[dim]Generates a ready-to-run team file.[/]");
        AnsiConsole.WriteLine();

        Scaffold scaffold;
        string   output;
        try
        {
            if (!TryParseVars(settings.Vars, out var given, out _error))
                throw new TemplateException(_error!);

            // --var model=… and --var endpoint=… are the same as --model and --endpoint.
            if (given.Remove("model", out var varModel))       settings.Model    ??= varModel;
            if (given.Remove("endpoint", out var varEndpoint)) settings.Endpoint ??= varEndpoint;

            var template = ResolveTemplate(settings, catalog);
            var detectedModel    = ResolveModel(settings);
            var detectedEndpoint = ResolveEndpoint(settings);
            AskForVariables(settings, template, given);
            output = ResolveOutputPath(settings);

            var project = Path.GetFileName(Directory.GetCurrentDirectory().TrimEnd(Path.DirectorySeparatorChar));
            var values  = TemplateScaffolder.ResolveValues(template, detectedModel, detectedEndpoint, project, given);
            scaffold    = TemplateScaffolder.Render(template, values, output);
        }
        catch (TemplateException ex)
        {
            _error = ex.Message;
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        AnsiConsole.WriteLine();

        if (!settings.Force)
        {
            var existing = scaffold.Files.Select(f => f.Path).Where(File.Exists).ToList();
            if (existing.Count > 0)
            {
                AnsiConsole.MarkupLine($"[yellow]{existing.Count} file(s) already exist:[/]");
                foreach (var f in existing)
                    AnsiConsole.MarkupLine($"  {Markup.Escape(f)}");

                if (settings.NoInteractive ||
                    !AnsiConsole.Confirm("[yellow]Overwrite?[/]"))
                {
                    AnsiConsole.MarkupLine("[yellow]Aborted.[/] Pass --force to overwrite without prompting.");
                    _error = $"{existing.Count} file(s) already exist: {string.Join(", ", existing)}. Pass --force to overwrite.";
                    return 1;
                }
            }
        }

        foreach (var file in scaffold.Files)
        {
            if (Path.GetDirectoryName(file.Path) is { Length: > 0 } fileDir) Directory.CreateDirectory(fileDir);
            await File.WriteAllTextAsync(file.Path, file.Content, cancellationToken);
        }

        await EnsureGitignoreEntryAsync(cancellationToken);
        var knowledgeScaffold = await ScaffoldKnowledgeAsync(settings.NoBoilerplate, cancellationToken);

        var model    = scaffold.Values["model"] ?? string.Empty;
        var endpoint = scaffold.Values["endpoint"];
        _result = new WireInitResult(scaffold.Template.Name, model, endpoint, scaffold.Team.Path,
            [.. scaffold.OtherFiles.Select(f => f.Path)], scaffold.Values);

        AnsiConsole.MarkupLine($"[green]✓[/] Config written → [bold]{Markup.Escape(output)}[/]");
        foreach (var file in scaffold.OtherFiles)
            AnsiConsole.MarkupLine($"  [green]↳[/] {Markup.Escape(Path.GetRelativePath(Directory.GetCurrentDirectory(), file.Path))}");
        foreach (var (path, created) in knowledgeScaffold)
        {
            var icon  = created ? "[green]✓[/]" : "[dim]·[/]";
            var label = created ? string.Empty  : " [dim](already exists)[/]";
            AnsiConsole.MarkupLine($"{icon} {Markup.Escape(path)}{label}");
        }
        var endpointDisplay = string.IsNullOrWhiteSpace(endpoint) ? "[dim](default)[/]" : Markup.Escape(endpoint);
        var usesModel = scaffold.Template.Files.Any(f =>
            TemplateRenderer.NamesUsed(f.Content).Contains("model", StringComparer.OrdinalIgnoreCase));
        AnsiConsole.MarkupLine(
            $"[dim]Template:[/] {Markup.Escape(scaffold.Template.Title)} [dim]({scaffold.Template.SourceLabel})[/]   " +
            (usesModel
                ? $"[dim]Model:[/] {Markup.Escape(model)}   [dim]Endpoint:[/] {endpointDisplay}"
                : "[dim]Models: as named in the team file; this template doesn't use {{{{model}}}}.[/]"));
        AnsiConsole.WriteLine();

        var table = new Table().Border(TableBorder.None).HideHeaders();
        table.AddColumn("").AddColumn("");
        table.AddRow("[dim]Review:[/]",   $"[dim]fuseraft config {Markup.Escape(output)}[/]");
        table.AddRow("[dim]Validate:[/]", $"[dim]fuseraft validate {Markup.Escape(output)}[/]");
        table.AddRow("[dim]Run:[/]",      $"[dim]fuseraft run --config {Markup.Escape(output)} \"Your task\"[/]");
        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();

        return 0;
    }

    /// <summary>Parses <c>--var name=value</c> items; a repeated name is an error.</summary>
    internal static bool TryParseVars(IEnumerable<string> items, out Dictionary<string, string> vars, out string? error)
    {
        vars  = new(StringComparer.OrdinalIgnoreCase);
        error = null;
        foreach (var item in items)
        {
            var eq = item.IndexOf('=');
            if (eq <= 0)
            {
                error = $"--var '{item}' isn't name=value.";
                return false;
            }
            var name = item[..eq].Trim();
            if (!vars.TryAdd(name, item[(eq + 1)..]))
            {
                error = $"--var sets '{name}' twice.";
                return false;
            }
        }
        return true;
    }

    private static TeamTemplate ResolveTemplate(InitSettings settings, TemplateCatalog catalog)
    {
        foreach (var problem in catalog.Problems)
            AnsiConsole.MarkupLine($"[yellow]![/] [dim]{Markup.Escape(problem)}[/]");

        if (settings.Template is { Length: > 0 } value)
            return catalog.Resolve(value);
        if (settings.NoInteractive)
            return catalog.Resolve(TemplateCatalog.DefaultTemplate);

        return AnsiConsole.Prompt(
            new SelectionPrompt<TeamTemplate>()
                .Title("Team template:")
                .PageSize(12)
                .UseConverter(t =>
                    $"[bold]{Markup.Escape(t.Title)}[/]" +
                    (t.Source == TemplateSource.Builtin ? "" : $" [cyan]({t.SourceLabel})[/]") +
                    $"  [dim]{Markup.Escape(t.Description)}[/]")
                .AddChoices(catalog.Templates));
    }

    // Asks for each declared variable --var didn't set; a blank answer keeps the default.
    private static void AskForVariables(InitSettings settings, TeamTemplate template, Dictionary<string, string> given)
    {
        if (settings.NoInteractive) return;
        foreach (var v in template.Variables.Where(v => !given.ContainsKey(v.Name)))
        {
            var label  = Markup.Escape(v.Description is { Length: > 0 } d ? $"{d} ({v.Name})" : v.Name);
            var prompt = new TextPrompt<string>($"{label}:");
            if (v.Default is { Length: > 0 } def) prompt.DefaultValue(def);
            else if (!v.Required) prompt.AllowEmpty();
            var answer = AnsiConsole.Prompt(prompt);
            given[v.Name] = string.IsNullOrEmpty(answer) ? v.Default ?? string.Empty : answer;
        }
    }

    private static string ResolveModel(InitSettings settings)
    {
        var defaultModel = settings.Model ?? DetectDefaultModel();
        if (settings.NoInteractive || settings.Model is not null) return defaultModel;

        var model = AnsiConsole.Prompt(
            new TextPrompt<string>("Model ID:")
                .DefaultValue(defaultModel)
                .AllowEmpty());
        return string.IsNullOrWhiteSpace(model) ? defaultModel : model;
    }

    private static string? ResolveEndpoint(InitSettings settings)
    {
        var configEndpoint  = UserConfigStore.Load().Config?.Endpoint;
        var defaultEndpoint = settings.Endpoint
            ?? (string.IsNullOrWhiteSpace(configEndpoint) ? null : configEndpoint);

        if (settings.NoInteractive || settings.Endpoint is not null) return defaultEndpoint;

        var prompt = new TextPrompt<string>("Provider URL:").AllowEmpty();
        if (defaultEndpoint is not null) prompt.DefaultValue(defaultEndpoint);
        var input = AnsiConsole.Prompt(prompt);
        return string.IsNullOrWhiteSpace(input) ? defaultEndpoint : input;
    }

    private static string ResolveOutputPath(InitSettings settings)
    {
        var defaultPath = settings.OutputPath ?? ".fuseraft/config/orchestration.yaml";
        if (settings.NoInteractive || settings.OutputPath is not null) return defaultPath;

        var path = AnsiConsole.Prompt(
            new TextPrompt<string>("Output path:")
                .DefaultValue(defaultPath)
                .AllowEmpty());
        return string.IsNullOrWhiteSpace(path) ? defaultPath : path;
    }

    private static async Task<IReadOnlyList<(string Path, bool Created)>> ScaffoldKnowledgeAsync(
        bool noBoilerplate, CancellationToken cancellationToken)
    {
        var result = new List<(string, bool)>();

        // Directories — always created (idempotent). Decision/Objective plugins
        // write into these and don't create them on demand.
        var dirs = new[]
        {
            ".fuseraft/knowledge/decisions/archive",
            ".fuseraft/knowledge/repository",
            ".fuseraft/knowledge/objectives",
        };
        foreach (var d in dirs)
            Directory.CreateDirectory(d);

        if (!noBoilerplate)
        {
            // architecture.yaml — only if absent.
            const string archPath = ".fuseraft/architecture.yaml";
            if (!File.Exists(archPath))
            {
                await File.WriteAllTextAsync(archPath, DefaultArchitectureYaml, cancellationToken);
                result.Add((archPath, true));
            }
            else
            {
                result.Add((archPath, false));
            }

            // lifecycle.yaml — only if absent.
            const string lcPath = ".fuseraft/knowledge/lifecycle.yaml";
            if (!File.Exists(lcPath))
            {
                await File.WriteAllTextAsync(lcPath, DefaultLifecycleYaml, cancellationToken);
                result.Add((lcPath, true));
            }
            else
            {
                result.Add((lcPath, false));
            }
        }

        // .fuseraftignore — only if absent.
        const string ignorePath = ".fuseraft/.fuseraftignore";
        if (!File.Exists(ignorePath))
        {
            await File.WriteAllTextAsync(ignorePath, DefaultFuseraftIgnore, cancellationToken);
            result.Add((ignorePath, true));
        }
        else
        {
            result.Add((ignorePath, false));
        }

        return result;
    }

    private const string DefaultArchitectureYaml = """
        # Architecture layer manifest — fuseraft arch check reads this file.
        #
        # Language: which source files and import statements to scan.
        # Supported values:
        #   csharp (default)  python  java  typescript  javascript  go  rust  ruby
        # Unknown values fall back to csharp.
        #
        Language: csharp

        # Layers define named regions of your codebase and their allowed dependencies.
        #
        # Name        — display name used in violation reports.
        # Paths       — source path prefixes that belong to this layer (relative to project root).
        # Namespaces  — module/namespace prefixes owned by this layer.
        #               csharp: inferred as "fuseraft.<Name>" when omitted.
        #               All other languages: must be declared explicitly. Examples:
        #                 python     — myapp.core
        #                 java       — com.example.core
        #                 typescript — src/core  (or @myorg/core for packages)
        #                 go         — github.com/myorg/myrepo/core
        #                 rust       — myapp::core
        #                 ruby       — myapp/core
        # MayDependOn — names of layers this layer is allowed to import from.
        #               Omit or leave empty to forbid all cross-layer imports.
        #
        # Quick start — run `fuseraft repl` and paste this prompt to auto-populate:
        #   "Read the source tree and populate .fuseraft/architecture.yaml with the
        #    actual layers, source paths, namespace prefixes, and MayDependOn rules
        #    for this project. Set Language to the project's primary language.
        #    Use write_file to save the result."
        #
        Layers:
          - Name: Core
            Paths:
              - src/Core/
            MayDependOn: []

          - Name: Infrastructure
            Paths:
              - src/Infrastructure/
            MayDependOn:
              - Core

          - Name: Orchestration
            Paths:
              - src/Orchestration/
            MayDependOn:
              - Core
              - Infrastructure

          - Name: Cli
            Paths:
              - src/Cli/
            MayDependOn:
              - Core
              - Infrastructure
              - Orchestration
        """;

    private const string DefaultLifecycleYaml = """
        # Knowledge lifecycle policy — fuseraft knowledge gc reads this file.
        # All values are in days. Run: fuseraft knowledge gc
        #
        # AdrRetentionDays: days after Superseded status before archiving (0 = immediate).
        AdrRetentionDays: 0
        #
        # MemoryReinforceWindowDays: Approved memories not reinforced within this window
        #   are demoted back to Candidate for re-review.
        MemoryReinforceWindowDays: 90
        #
        # ConfidenceDecayDays: Verified provenance claims older than this (with no ExpiresAt)
        #   decay to Inferred. Set to 0 to disable decay.
        ConfidenceDecayDays: 30
        #
        # OrphanedNodeGracePeriodDays: graph nodes with no edges and no recent file touch
        #   are pruned after this many days. Set to 0 to disable.
        OrphanedNodeGracePeriodDays: 7
        #
        # MaxProvenanceAgeDays: expired provenance records (past ExpiresAt) are archived
        #   after this many additional days. 0 = archive immediately.
        MaxProvenanceAgeDays: 0
        #
        # MemoryCandidatePruningDays: Candidate memories not reinforced within this window
        #   are permanently deleted from knowledge/repository/. Set to 0 to disable.
        MemoryCandidatePruningDays: 180
        """;

    private const string DefaultFuseraftIgnore = """
        # .fuseraftignore — marks which .fuseraft/ files fuseraft tooling treats as ephemeral.
        # Paths are relative to .fuseraft/. Syntax is gitignore-style; prefix ! to un-ignore.
        #
        # Respected by: fuseraft sessions --cleanup, fuseraft knowledge gc --apply
        # Does not affect .gitignore — git tracking is controlled by your project's .gitignore.

        # ── Ephemeral session data ──────────────────────────────────────────────────
        # Large, agent-internal files that are reproducible and not useful to retain.
        # Pruned by: fuseraft sessions --cleanup
        sessions/**/read_cache.json
        sessions/**/tool-results/
        sessions/**/ctx_viz.html
        sessions/**/events.jsonl
        sessions/**/brief-review.json

        # ── Logs ───────────────────────────────────────────────────────────────────
        # Pruned by: fuseraft knowledge gc --apply
        logs/**

        # ── State ──────────────────────────────────────────────────────────────────
        # Pruned by: fuseraft knowledge gc --apply
        state/knowledge_findings.json
        state/provenance.archive.json

        # ── Keep these ─────────────────────────────────────────────────────────────
        # Session artifacts worth retaining for inspection and handoff continuity.
        !sessions/*/brief.json
        !sessions/*/brief.brownfield.json
        !sessions/*/conventions.json
        !sessions/*/context_summary.md
        !sessions/*/intents.json
        """;

    private static async Task EnsureGitignoreEntryAsync(CancellationToken cancellationToken)
    {
        var gitignorePath = Path.Combine(Directory.GetCurrentDirectory(), ".gitignore");
        if (!File.Exists(gitignorePath)) return;

        var lines = await File.ReadAllLinesAsync(gitignorePath, cancellationToken);

        // Remove old blanket entry — entire .fuseraft/ should now be tracked.
        var blanketIndex = Array.FindIndex(lines, l => l.Trim() == ".fuseraft");
        if (blanketIndex >= 0)
        {
            var updated = lines.ToList();
            updated.RemoveAt(blanketIndex);
            await File.WriteAllLinesAsync(gitignorePath, updated, cancellationToken);
            lines = [.. updated];
        }

        // Remove old allowlist block — runtime artifacts are now global, not local.
        if (lines.Any(l => l.Trim() == ".fuseraft/*"))
        {
            var updated = lines
                .Where(l =>
                {
                    var t = l.Trim();
                    return t != ".fuseraft/*"
                        && t != "!.fuseraft/.fuseraftignore"
                        && t != "!.fuseraft/config/"  && t != "!.fuseraft/config/**"
                        && t != "!.fuseraft/context/" && t != "!.fuseraft/context/**"
                        && t != "!.fuseraft/knowledge/" && t != "!.fuseraft/knowledge/**"
                        && t != ".fuseraft/knowledge/repository/";
                })
                .ToList();
            // Also strip the comment line that typically precedes the block.
            updated = updated
                .Where(l => !l.TrimStart('#', ' ').StartsWith("fuseraft runtime artifact", StringComparison.OrdinalIgnoreCase))
                .ToList();
            await File.WriteAllLinesAsync(gitignorePath, updated, cancellationToken);
            lines = [.. updated];
        }

        // Already has the new denylist block — nothing to do.
        if (lines.Any(l => l.Contains(".fuseraft/state/"))) return;

        const string block = """

            # .fuseraft/ — user-authored; runtime artifacts live globally in ~/.fuseraft/
            # Stale local runtime dirs from before the global migration — delete once confirmed empty
            .fuseraft/state/
            .fuseraft/logs/
            .fuseraft/sessions/
            .fuseraft/knowledge/repository/
            .fuseraft/memory/
            """;

        await File.AppendAllTextAsync(gitignorePath, block + Environment.NewLine, cancellationToken);
        AnsiConsole.MarkupLine("[green]✓[/] Updated [bold].gitignore[/] — [dim].fuseraft/[/] user-authored content will be tracked; stale runtime dirs excluded");
    }

    private static string DetectDefaultModel()
    {
        var saved = UserConfigStore.Load().Config?.ModelId;
        if (!string.IsNullOrWhiteSpace(saved)) return saved;

        foreach (var (envVar, model) in ProviderDefaults)
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envVar)))
                return model;
        return "gpt-4o";
    }
}
