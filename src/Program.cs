using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Display;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Display;
using ContextAddCommand    = fuseraft.Cli.Commands.Context.ContextAddCommand;
using ContextListCommand   = fuseraft.Cli.Commands.Context.ContextListCommand;
using ContextRemoveCommand = fuseraft.Cli.Commands.Context.ContextRemoveCommand;
using ContextReplayCommand = fuseraft.Cli.Commands.Context.ContextReplayCommand;
using fuseraft.Cli.Commands.Log;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Commands.Schedule;
using fuseraft.Cli.Commands.Objective;
using fuseraft.Cli.Commands.Memory;
using fuseraft.Cli.Commands.Eval;
using fuseraft.Cli.Commands.Skills;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Logging;
using fuseraft.Infrastructure.Plugins;

ConfigureConsoleEncoding();

// Tab completion: answered from the cached command model when there is one; otherwise the app runs `cli xmldoc`
// below (and caches it). The words being completed never reach the flag pre-parsing.
string[]? completionArgs = null;
if (args is [fuseraft.Cli.Completion.ShellCompletion.Verb, ..])
{
    var completionVersion = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    if (fuseraft.Cli.Completion.ShellCompletion.TryAnswerFromCache(args, completionVersion, Console.Out)) return 0;
    completionArgs = args;
    args = ["cli", "xmldoc"];
}

// Catch crashes on background threads (not covered by Spectre's SetExceptionHandler).
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    if (e.ExceptionObject is not Exception ex) return;
    try
    {
        var path = CrashDumper.Write(ex, args);
        AnsiConsole.MarkupLine($"[red]Unhandled crash — dump written to:[/] {Markup.Escape(path)}");
    }
    catch (Exception crashEx) { System.Diagnostics.Debug.WriteLine($"[CrashReporter] {crashEx.Message}"); }
};

// --version: print and exit before Spectre starts.
// Handled here rather than via cfg.SetApplicationVersion because Spectre can
// confuse --version with -v (--verbose) when a default command is registered.
if (args.Any(a => a is "--version" or "-v"))
{
    var ver = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion ?? "unknown";
    Console.WriteLine($"fuseraft {ver}");
    return 0;
}

// Pre-parse --verbose, --output, and --vscode before Spectre so these flags
// can configure global state before any services or commands are built.
bool verbose   = args.Any(a => a is "--verbose");
bool vsCodeArg = args.Any(a => a is "--vscode");
// An ACP server's stdout is JSON-RPC, as the bridge's is JSONL: logs go to stderr for both.
bool stdioProtocol = vsCodeArg || args.FirstOrDefault() == "acp";
if (vsCodeArg)
    OrchestratorConfigLoader.VsCodeMode = true;
string? outputPath = null;
for (int i = 0; i < args.Length - 1; i++)
    if (args[i] is "-o" or "--output") { outputPath = args[i + 1]; break; }

// Serilog is configured here and forwarded into Microsoft.Extensions.Logging
// so that all SK and orchestration logs flow through the same pipeline.
// In vscode mode, route ALL console output to stderr so that stdout stays a
// clean newline-delimited JSON stream for the webview panel bridge.
const string LogTemplate = "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";

// SecretMaskingTextFormatter wraps the standard template formatter so API keys are
// redacted before reaching any sink — console, app.log, and debug sidecar alike.
var maskedFormatter = new SecretMaskingTextFormatter(
    new MessageTemplateTextFormatter(LogTemplate, null));

var logConfig = new LoggerConfiguration()
    .MinimumLevel.Is(verbose ? LogEventLevel.Debug : LogEventLevel.Information)
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("System", LogEventLevel.Warning)
    // The MCP SDK logs every connection step and each line a server writes to stderr at Information, which
    // landed in the REPL's conversation; the REPL keeps a server's stderr for /mcp log instead.
    .MinimumLevel.Override("ModelContextProtocol", LogEventLevel.Warning)
    .Enrich.FromLogContext();

// In VSCode mode all output must go to stderr so stdout stays a clean JSON stream.
// Otherwise route through AnsiConsole so Serilog lines coordinate with live displays
// (spinner, Status) and never land on the wrong terminal row.
if (stdioProtocol)
    logConfig = logConfig.WriteTo.Console(formatter: maskedFormatter, standardErrorFromLevel: LogEventLevel.Verbose);
else
    logConfig = logConfig.WriteTo.Sink(new AnsiConsoleSink(maskedFormatter));

// Always write Warning+ to .fuseraft/logs/app.log so store-corruption and other
// runtime warnings survive past the terminal session. Not for uninstall, which may be deleting that folder.
if (args.FirstOrDefault() != "uninstall")
    logConfig = logConfig.WriteTo.File(
        formatter: maskedFormatter,
        path: FuseraftPaths.ExpandProjectPaths(FuseraftPaths.LocalAppLog, FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory())),
        restrictedToMinimumLevel: LogEventLevel.Warning,
        fileSizeLimitBytes: 5_000_000,
        rollOnFileSizeLimit: true,
        retainedFileCountLimit: 3);

// When --verbose and --output are both set, write the debug log to a sidecar file
// (<output>.debug.log) so the transcript file contains only clean session content.
if (verbose && outputPath is not null)
{
    var logDir = Path.GetDirectoryName(outputPath);
    if (!string.IsNullOrEmpty(logDir)) Directory.CreateDirectory(logDir);
    logConfig = logConfig.WriteTo.File(
        formatter: maskedFormatter,
        path: outputPath + ".debug.log");
}

Log.Logger = logConfig.CreateLogger();

// Service registration
var services = new ServiceCollection();
services.AddLogging(logging =>
{
    logging.ClearProviders();
    logging.AddSerilog(Log.Logger, dispose: false);
    logging.SetMinimumLevel(verbose ? LogLevel.Debug : LogLevel.Information);
});

services.AddSingleton(sp => new PluginRegistry(sp.GetRequiredService<ILoggerFactory>()).RegisterDefaults());
services.AddSingleton<ISessionStore, JsonSessionStore>();

// Commands are resolved via DI, register them so Spectre can inject dependencies.
services.AddTransient<RunCommand>();
services.AddTransient<ServeCommand>();
services.AddTransient<AttachCommand>();
services.AddTransient<PluginsCommand>();
services.AddTransient<ShowConfigCommand>();
services.AddTransient<ValidateConfigCommand>();
services.AddTransient<SessionsCommand>();
services.AddTransient<InitCommand>();
services.AddTransient<ContextAddCommand>();
services.AddTransient<ContextListCommand>();
services.AddTransient<ContextRemoveCommand>();
services.AddTransient<ContextReplayCommand>();
services.AddTransient<ReplCommand>();
services.AddTransient<ExecCommand>();
services.AddTransient<DoctorCommand>();
services.AddTransient<fuseraft.Cli.Completion.CompletionCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsAddCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsListCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsRemoveCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsUpdateCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsEnableCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsDisableCommand>();
services.AddTransient<fuseraft.Cli.Commands.Extensions.ExtensionsApproveCommand>();
services.AddTransient<ScheduleAddCommand>();
services.AddTransient<ScheduleListCommand>();
services.AddTransient<ScheduleRemoveCommand>();
services.AddTransient<ScheduleRunCommand>();
services.AddTransient<SkillsAddCommand>();
services.AddTransient<SkillsListCommand>();
services.AddTransient<SkillsRemoveCommand>();
services.AddTransient<SkillsCurationLogCommand>();
services.AddTransient<SkillsValidateCommand>();
services.AddTransient<LogEventsCommand>();
services.AddTransient<LogReplCommand>();
services.AddTransient<LogAppCommand>();
services.AddTransient<LogAuditCommand>();
services.AddTransient<UpdateCommand>();
services.AddTransient<MemoryDeleteCommand>();
services.AddTransient<MemoryListCommand>();
services.AddTransient<ObjectiveCreateCommand>();
services.AddTransient<ObjectiveListCommand>();
services.AddTransient<ObjectiveStatusCommand>();
services.AddTransient<EvalCommand>();
services.AddTransient<EvalInitCommand>();
services.AddTransient<KeychainCommand>();
services.AddTransient<ModelsCommand>();
services.AddTransient<SettingsShowCommand>();
services.AddTransient<SettingsSetCommand>();
services.AddTransient<SettingsTrustCommand>();

// Use CommandApp<ReplCommand> so bare `fuseraft` drops straight into the REPL.
var registrar = new ServiceCollectionRegistrar(services);
var app = new CommandApp<ReplCommand>(registrar);
app.WithDescription("Chat with a model in your terminal, or run a team of agents. Run fuseraft with no command to start a chat; the options below set up that chat.");

// MinVer stamps the full semver (including pre-release and git hash) into
// AssemblyInformationalVersionAttribute at build time — no manual file needed.
var version = typeof(Program).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
    ?.InformationalVersion ?? "unknown";

app.Configure(cfg =>
{
    cfg.SetApplicationName("fuseraft");
    cfg.SetApplicationVersion(version);
    cfg.SetInterceptor(new fuseraft.Cli.UnknownOptionWarning());
    cfg.SetHelpProvider(new fuseraft.Cli.GroupedHelpProvider(cfg.Settings));

    var helpStyle = ThemeDetector.HelpStyle;
    if (helpStyle is not null)
        cfg.Settings.HelpProviderStyles = helpStyle;
    cfg.SetExceptionHandler((ex, _) =>
    {
        AnsiConsole.WriteLine();

        if (ex is CommandParseException or CommandRuntimeException { InnerException: null })
        {
            // Pretty points at the bad word and carries Spectre's "Did you mean …?"; the message alone drops both.
            if (ex is CommandAppException { Pretty: { } pretty }) AnsiConsole.Write(pretty);
            else AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(ex.Message)}");
            AnsiConsole.MarkupLine($"[grey]Run [{ThemeDetector.Human}]fuseraft --help[/] for usage information.[/]");
            return 1;
        }

        if (fuseraft.Core.Exceptions.AgentSetupException.FindIn(ex) is { } setupError)
        {
            AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(setupError.Message)}");
            return 1;
        }

        // Write crash dump before printing the exception so the path is visible even
        // if the terminal scrolls away from the stack trace.
        string? dumpPath = null;
        try { dumpPath = CrashDumper.Write(ex, args); }
        catch (Exception crashEx) { System.Diagnostics.Debug.WriteLine($"[CrashReporter] {crashEx.Message}"); }

        AnsiConsole.WriteException(ex, ExceptionFormats.ShortenPaths);

        // Walk the exception chain for API response body — helps diagnose 400/4xx errors.
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.ClientModel.ClientResultException cre)
            {
                var body = cre.GetRawResponse()?.Content.ToString();
                if (!string.IsNullOrWhiteSpace(body))
                {
                    AnsiConsole.MarkupLine($"[{ThemeDetector.Warning}]API response body:[/]");
                    AnsiConsole.WriteLine(body);
                }
                break;
            }
        }

        if (dumpPath is not null)
            AnsiConsole.MarkupLine($"[dim]Crash dump: {Markup.Escape(dumpPath)}[/]");

        return 1;
    });

    cfg.AddExample();
    cfg.AddExample("--model", "claude-sonnet-5-5");
    cfg.AddExample("--resume");
    cfg.AddExample("init");
    cfg.AddExample("run", "\"Add input validation to the signup form\"");

    cfg.AddCommand<ReplCommand>("repl")
        .WithDescription("Chat with a model (the same as fuseraft with no command).")
        .WithExample(["repl"])
        .WithExample(["repl", "--model", "gpt-6.2-sol"])
        .WithExample(["repl", "--model", "claude-sonnet-5-5", "--system", "You are a helpful coding assistant."])
        .WithExample(["repl", "--model", "claude-sonnet-5-5", "--save"]);

    cfg.AddCommand<ExecCommand>("exec")
        .WithDescription("Run the chat agent on one task and exit, for scripts and CI.")
        .WithExample(["exec", "\"fix the failing test\""])
        .WithExample(["exec", "--approve", "edits", "\"add a Usage section to the README\""])
        .WithExample(["exec", "-o", "json", "\"summarize what changed on this branch\""]);

    cfg.AddCommand<DoctorCommand>("doctor")
        .WithDescription("Check your setup: settings, model and key, the endpoint, tools on PATH, hooks, MCP servers and commands")
        .WithExample("doctor")
        .WithExample("doctor", "--offline", "--json");

    cfg.AddCommand<fuseraft.Cli.Completion.CompletionCommand>("completion")
        .WithDescription("Print the tab-completion script for bash, zsh, fish or powershell")
        .WithExample("completion", "bash")
        .WithExample("completion", "zsh");

    cfg.AddBranch("extensions", branch =>
    {
        branch.SetDescription("Install bundles of skills, subagents, commands, styles, MCP servers and hooks from a git URL or a folder");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsAddCommand>("add")
            .WithDescription("Install an extension; its MCP servers and hooks run only once you approve them")
            .WithExample("extensions", "add", "https://git.example.com/team/fuseraft-tools.git")
            .WithExample("extensions", "add", "./tools/my-extension");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsListCommand>("list")
            .WithDescription("List installed extensions");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsUpdateCommand>("update")
            .WithDescription("Get the latest version of one extension, or all; changed MCP servers or hooks need approving again");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsRemoveCommand>("remove")
            .WithDescription("Uninstall an extension");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsEnableCommand>("enable")
            .WithDescription("Turn an extension back on for new chats");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsDisableCommand>("disable")
            .WithDescription("Turn an extension off for new chats, keeping it installed");
        branch.AddCommand<fuseraft.Cli.Commands.Extensions.ExtensionsApproveCommand>("approve")
            .WithDescription("Review and approve an extension's MCP servers and hooks");
    });

    cfg.AddCommand<SessionsCommand>("sessions")
        .WithDescription("List, show, export or delete saved chats and runs.")
        .WithExample(["sessions"])
        .WithExample(["sessions", "--all"])
        .WithExample(["sessions", "--delete", "a1b2c3d4"])
        .WithExample(["sessions", "--delete", "all"])
        .WithExample(["sessions", "--prune"])
        .WithExample(["sessions", "--cleanup", "--older-than", "30d"])
        .WithExample(["sessions", "--cleanup", "--older-than", "2w", "--project", "brewer"])
        .WithExample(["sessions", "--export", "3b264d9f", "--output", "chat.md"]);

    cfg.AddCommand<ModelsCommand>("models")
        .WithDescription("List the models your provider offers.")
        .WithExample(["models"]);

    cfg.AddBranch("memory", branch =>
    {
        branch.SetDescription("List and delete what chats and agents have remembered.");

        branch.AddCommand<MemoryListCommand>("list")
            .WithDescription("List stored REPL/agent memories.")
            .WithExample(["memory", "list"])
            .WithExample(["memory", "list", "--agent", "reviewer"]);

        branch.AddCommand<MemoryAgentsCommand>("agents")
            .WithDescription("List the agents that have stored memories.")
            .WithExample(["memory", "agents"]);

        branch.AddCommand<MemoryDeleteCommand>("delete")
            .WithDescription("Delete a stored REPL/agent memory by name, wipe the store with --all, or clear all generated history with --everything.")
            .WithExample(["memory", "delete", "build-command"])
            .WithExample(["memory", "delete", "--all"])
            .WithExample(["memory", "delete", "--all", "--agent", "reviewer"])
            .WithExample(["memory", "delete", "--everything"]);
    });

    cfg.AddBranch("skills", branch =>
    {
        branch.SetDescription("Add, list and remove skills, for every chat and team.");

        branch.AddCommand<SkillsAddCommand>("add")
            .WithDescription("Copy a skill into ~/.fuseraft/skills and add it to the search index.")
            .WithExample(["skills", "add", "../skills/sandbox-test"])
            .WithExample(["skills", "add", "~/my-skills/triage"]);

        branch.AddCommand<SkillsListCommand>("list")
            .WithDescription("List all installed global skills.")
            .WithExample(["skills", "list"]);

        branch.AddCommand<SkillsRemoveCommand>("remove")
            .WithDescription("Remove a global skill and drop it from the search index.")
            .WithExample(["skills", "remove", "triage"]);

        branch.AddCommand<SkillsCurationLogCommand>("curation-log")
            .WithDescription("View the skill curation log (~/.fuseraft/skill-curation.jsonl).")
            .WithExample(["skills", "curation-log"])
            .WithExample(["skills", "curation-log", "--last", "20"])
            .WithExample(["skills", "curation-log", "--outcome", "failed"]);

        branch.AddCommand<SkillsValidateCommand>("validate")
            .WithDescription("Validate a SKILL.md's frontmatter against the Agent Skills specification.")
            .WithExample(["skills", "validate"])
            .WithExample(["skills", "validate", "../skills/sandbox-test"]);
    });

    cfg.AddCommand<InitCommand>("init")
        .WithDescription("Set up a team file for this project from a template.")
        .WithExample(["init"])
        .WithExample(["init", ".fuseraft/config/my-team.yaml"])
        .WithExample(["init", "--template", "swe", "--model", "claude-sonnet-5-5"])
        .WithExample(["init", "--template", "solo", "--no-interactive"])
        .WithExample(["init", "--template", "./my-template", "--var", "testCommand=npm test"])
        .WithExample(["init", "--list-templates"]);

    // Register "run" explicitly so `fuseraft run "task"` also works.
    cfg.AddCommand<RunCommand>("run")
        .WithDescription("Give a task to a team of agents, as set up in a team file.")
        .WithExample(["run", "\"Build a REST API in Go with JWT auth\""])
        .WithExample(["run", "--config", "config/examples/devops-team.yaml", "\"Deploy to staging\""]);

    cfg.AddCommand<ValidateConfigCommand>("validate")
        .WithDescription("Check a team file and list every problem in it.")
        .WithExample(["validate", ".fuseraft/config/orchestration.yaml"])
        .WithExample(["validate", ".fuseraft/config/my-team.yaml", "--strict"]);

    cfg.AddCommand<ShowConfigCommand>("config")
        .WithDescription("Show a team file's agents, flow and settings.")
        .WithAlias("show-config")
        .WithExample(["config"])
        .WithExample(["config", "config/examples/devops-team.yaml"])
        .WithExample(["config", "--list"]);

    cfg.AddBranch("templates", branch =>
    {
        branch.SetDescription("Manage the templates fuseraft init uses: yours, this project's and the built-ins.");

        branch.AddCommand<TemplatesListCommand>("list")
            .WithDescription("List every template init can use, and where each comes from.")
            .WithExample(["templates", "list"]);

        branch.AddCommand<TemplatesValidateCommand>("validate")
            .WithDescription("Check that a template renders into a team file that loads, without writing anything.")
            .WithExample(["templates", "validate"])
            .WithExample(["templates", "validate", "./my-template"])
            .WithExample(["templates", "validate", "swe"]);

        branch.AddCommand<TemplatesAddCommand>("add")
            .WithDescription("Check a template folder, then install it into ~/.fuseraft/templates (or the project's, with --project).")
            .WithExample(["templates", "add", "../team-templates/review-team"])
            .WithExample(["templates", "add", "./review-team", "--project"]);

        branch.AddCommand<TemplatesRemoveCommand>("remove")
            .WithDescription("Remove an installed template.")
            .WithExample(["templates", "remove", "review-team"]);
    });

    cfg.AddBranch("context", branch =>
    {
        branch.SetDescription("Add documents and other reference material for a team's agents.");

        branch.AddCommand<ContextAddCommand>("add")
            .WithDescription("Import a file or directory into the session context store.")
            .WithExample(["context", "add", "~/docs/architecture.pdf"])
            .WithExample(["context", "add", "~/data/schema.sql", "--name", "db-schema"])
            .WithExample(["context", "add", "~/specs/", "--name", "specs", "--description", "Product specifications"]);

        branch.AddCommand<ContextListCommand>("list")
            .WithDescription("List all imported context items.")
            .WithExample(["context", "list"]);

        branch.AddCommand<ContextRemoveCommand>("remove")
            .WithDescription("Remove a context item and delete its copied files.")
            .WithExample(["context", "remove", "db-schema"]);

        branch.AddCommand<ContextReplayCommand>("replay")
            .WithDescription("Replay a saved REPL chat under each context policy, without calling a model, and compare what each would send.")
            .WithExample(["context", "replay", "8af2106f"])
            .WithExample(["context", "replay", "8af2106f", "--budget", "32000"]);
    });

    cfg.AddBranch("objective", branch =>
    {
        branch.SetDescription("Track a long-running goal across sessions.");

        branch.AddCommand<ObjectiveCreateCommand>("create")
            .WithDescription("Create a new long-horizon objective.")
            .WithExample(["objective", "create", "--title", "Ship the v2 API", "--description", "Every endpoint migrated and documented"])
            .WithExample(["objective", "create", "--title", "Refactor auth", "--tasks", "Design,Implement,Test"]);

        branch.AddCommand<ObjectiveListCommand>("list")
            .WithDescription("List objectives, optionally filtered by status.")
            .WithExample(["objective", "list"])
            .WithExample(["objective", "list", "--status", "Active"]);

        branch.AddCommand<ObjectiveStatusCommand>("status")
            .WithDescription("Show detailed status and progress for a specific objective.")
            .WithExample(["objective", "status", "OBJ-0001"]);
    });

    cfg.AddBranch("schedule", branch =>
    {
        branch.SetDescription("Run team tasks on a schedule (cron).");

        branch.AddCommand<ScheduleAddCommand>("add")
            .WithDescription("Create a new scheduled job.")
            .WithExample(["schedule", "add", "nightly-audit", "--cron", "0 2 * * *", "--task", "Run a security audit and report findings"])
            .WithExample(["schedule", "add", "weekly-report", "--cron", "0 9 * * 1", "--task", "Generate a weekly status report", "--config", ".fuseraft/config/report.yaml"]);

        branch.AddCommand<ScheduleListCommand>("list")
            .WithDescription("List all scheduled jobs.")
            .WithExample(["schedule", "list"]);

        branch.AddCommand<ScheduleRemoveCommand>("remove")
            .WithDescription("Remove a scheduled job.")
            .WithExample(["schedule", "remove", "nightly-audit"]);

        branch.AddCommand<ScheduleEnableCommand>("enable")
            .WithDescription("Enable a scheduled job; it next runs at its next cron occurrence.")
            .WithExample(["schedule", "enable", "nightly-audit"]);

        branch.AddCommand<ScheduleDisableCommand>("disable")
            .WithDescription("Disable a scheduled job without removing it.")
            .WithExample(["schedule", "disable", "nightly-audit"]);

        branch.AddCommand<ScheduleRunCommand>("run")
            .WithDescription("Execute all due jobs, or force-run a specific job by name.")
            .WithExample(["schedule", "run"])
            .WithExample(["schedule", "run", "--name", "nightly-audit"])
            .WithExample(["schedule", "run", "--dry-run"]);
    });

    cfg.AddBranch("eval", branch =>
    {
        branch.SetDescription("Test a team against a suite of cases (evals).");

        branch.AddCommand<EvalCommand>("run")
            .WithDescription("Run an eval suite and report pass/fail per case.")
            .WithExample(["eval", "run", ".fuseraft/evals/suite.yaml"])
            .WithExample(["eval", "run", ".fuseraft/evals/suite.yaml", "--filter", "smoke"])
            .WithExample(["eval", "run", ".fuseraft/evals/suite.yaml", "--output", "results.jsonl"])
            .WithExample(["eval", "run", ".fuseraft/evals/suite.yaml", "--ci"]);

        branch.AddCommand<EvalInitCommand>("init")
            .WithDescription("Scaffold a new eval suite YAML with annotated example cases.")
            .WithExample(["eval", "init"])
            .WithExample(["eval", "init", ".fuseraft/evals/my-suite.yaml"])
            .WithExample(["eval", "init", "--name", "Smoke Tests", "--config", ".fuseraft/config/orchestration.yaml"])
            .WithExample(["eval", "init", "--no-interactive"]);
    });

    cfg.AddBranch("bot", branch =>
    {
        branch.SetDescription("Create and manage bots: agents with a goal that wake on a schedule or event and work on their own.");

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotNewCommand>("new")
            .WithDescription("Create a bot (.fuseraft/bots/<name>.md).")
            .WithExample(["bot", "new", "ci-medic", "--description", "Keeps main green", "--goal", "main's CI passes", "--event", "ciFailed", "--tools", "*"])
            .WithExample(["bot", "new", "docs-gardener", "--cron", "0 9 * * 1"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotListCommand>("list")
            .WithDescription("List the project's bots: triggers, last wake, budget and inbox.")
            .WithExample(["bot", "list"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotShowCommand>("show")
            .WithDescription("Show one bot in full, with its notes, inbox and recent wakes.")
            .WithExample(["bot", "show", "ci-medic"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotWakeCommand>("wake")
            .WithDescription("Wake a bot now, optionally with a message. Nobody is asked anything while it runs.")
            .WithExample(["bot", "wake", "ci-medic"])
            .WithExample(["bot", "wake", "ci-medic", "Look at the flaky ShellPlugin test"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotTickCommand>("tick")
            .WithDescription("Wake every bot whose triggers are due. Call it from cron, or leave it running with --watch.")
            .WithExample(["bot", "tick"])
            .WithExample(["bot", "tick", "--watch"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotAuditCommand>("audit")
            .WithDescription("A bot's audit log: every call its rules allowed, asked about or refused, and who answered. --verify checks it wasn't edited.")
            .WithExample(["bot", "audit", "ci-medic"])
            .WithExample(["bot", "audit", "ci-medic", "--verify"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotServeCommand>("serve")
            .WithDescription("Run the project's bots on this machine and serve them to a dashboard such as fuseraft-web (GET /bots).")
            .WithExample(["bot", "serve"])
            .WithExample(["bot", "serve", "--bind", "0.0.0.0", "--tokens-file", "tokens.txt", "--tls-cert", "cert.pem", "--tls-key", "key.pem"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotChatCommand>("chat")
            .WithDescription("Talk to a bot: the REPL as the bot, in its own session, with you there to approve.")
            .WithExample(["bot", "chat", "ci-medic"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotInboxCommand>("inbox")
            .WithDescription("List what the bots are waiting on you for: denied tool calls and questions.")
            .WithExample(["bot", "inbox"])
            .WithExample(["bot", "inbox", "ci-medic", "--all"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotResolveCommand>("approve")
            .WithDescription("Approve an inbox item, once or (--always) from now on.")
            .WithExample(["bot", "approve", "ci-medic", "a1b2c3", "--always"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotResolveCommand>("deny")
            .WithDescription("Deny an inbox item, optionally with a reason for the bot.")
            .WithExample(["bot", "deny", "ci-medic", "a1b2c3", "Don't push to main; open a PR"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotResolveCommand>("answer")
            .WithDescription("Answer a bot's question.")
            .WithExample(["bot", "answer", "ci-medic", "d4e5f6", "Skip the flaky test and file an issue"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotSendCommand>("send")
            .WithDescription("Leave a bot a message for its next wake.")
            .WithExample(["bot", "send", "ci-medic", "The release branch is frozen until Friday"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotLogCommand>("log")
            .WithDescription("Show a bot's wakes and their reports, newest first.")
            .WithExample(["bot", "log", "ci-medic"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotEnableCommand>("enable")
            .WithDescription("Review what a bot may do and let it run here. Needed for a bot file you didn't create, and after it changes.")
            .WithExample(["bot", "enable", "ci-medic"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotPauseCommand>("pause")
            .WithDescription("Stop a bot's triggers waking it.")
            .WithExample(["bot", "pause", "ci-medic"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotPauseCommand>("resume")
            .WithDescription("Let a paused bot's triggers wake it again.")
            .WithExample(["bot", "resume", "ci-medic"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.BotRemoveCommand>("rm")
            .WithDescription("Remove a bot, and its notes, runs, inbox and clean worktree unless --keep-state.")
            .WithExample(["bot", "rm", "ci-medic"]);
    });

    cfg.AddBranch("crew", branch =>
    {
        branch.SetDescription("Choose which machine runs this project's bots, when several could.");
        branch.SetDefaultCommand<fuseraft.Cli.Commands.Bot.CrewStatusCommand>();

        branch.AddCommand<fuseraft.Cli.Commands.Bot.CrewStatusCommand>("status")
            .WithDescription("Show which machine runs the crew, checked on the remote now.")
            .WithExample(["crew", "status"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.CrewTakeCommand>("take")
            .WithDescription("Run the crew on this machine from now on, taking it over from the one running it.")
            .WithExample(["crew", "take"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.CrewReleaseCommand>("release")
            .WithDescription("Stop running the crew here. The next machine that ticks takes it, with its triggers where they stand.")
            .WithExample(["crew", "release"]);

        branch.AddCommand<fuseraft.Cli.Commands.Bot.CrewLeaseCommand>("lease")
            .WithDescription("off: run the crew here without coordinating machines (for a repo you can't push to). on: coordinate again.")
            .WithExample(["crew", "lease", "off"]);
    });

    cfg.AddCommand<fuseraft.Cli.Commands.Bot.PolicyCommand>("policy")
        .WithDescription("Show the organization policy in force, and which of this project's team files break it.")
        .WithExample(["policy"]);

    cfg.AddBranch("work", branch =>
    {
        branch.SetDescription("The crew's work items: what each station has, what waits on a person, and what it cost.");
        branch.SetDefaultCommand<fuseraft.Cli.Commands.Bot.WorkListCommand>();
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkListCommand>("list")
            .WithDescription("List open work items, those waiting on a person first.")
            .WithExample(["work", "list", "--state", "waitingOnPerson"]);
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkShowCommand>("show")
            .WithDescription("Show one item in full, with its history.")
            .WithExample(["work", "show", "w1a2b3c"]);
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkAddCommand>("add")
            .WithDescription("Queue work at a station (a bot of the crew).")
            .WithExample(["work", "add", "Add a --verbose flag", "--station", "builder", "--detail", "fuseraft --verbose prints debug logs"]);
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkResolveCommand>("resolve")
            .WithDescription("Answer an item waiting on a person, and queue it again.")
            .WithExample(["work", "resolve", "w1a2b3c", "Use the staging database"]);
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkPassCommand>("pass")
            .WithDescription("Move an open item to another station's queue.")
            .WithExample(["work", "pass", "w1a2b3c", "reviewer", "--note", "Check the migration"]);
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkCancelCommand>("cancel")
            .WithDescription("Stop an open item.")
            .WithExample(["work", "cancel", "w1a2b3c", "--note", "Duplicate of w9f8e7d"]);
        branch.AddCommand<fuseraft.Cli.Commands.Bot.WorkRetryCommand>("retry")
            .WithDescription("Queue a failed or cancelled item again.")
            .WithExample(["work", "retry", "w1a2b3c"]);
    });

    cfg.AddCommand<ServeCommand>("serve")
        .WithDescription("Keep a team running in the background, taking tasks from you (fuseraft attach) or from other agents (MCP).")
        .WithExample(["serve"])
        .WithExample(["serve", "--config", ".fuseraft/config/orchestration.yaml"])
        .WithExample(["serve", "--unattended-policy", "allow"])
        .WithExample(["serve", "--bind", "0.0.0.0"]);

    cfg.AddCommand<AttachCommand>("attach")
        .WithDescription("Connect to a running fuseraft serve and give it tasks.")
        .WithExample(["attach"])
        .WithExample(["attach", "--url", "ws://build-box.lan:24601/attach"]);

    cfg.AddCommand<fuseraft.Cli.Acp.AcpCommand>("acp")
        .WithDescription("Serve the Agent Client Protocol over stdio, for editors such as Zed and JetBrains IDEs.")
        .WithExample(["acp"])
        .WithExample(["acp", "--model", "claude-sonnet-5-5"]);

    cfg.AddBranch("settings", branch =>
    {
        branch.SetDescription("View or change your settings (~/.fuseraft/settings.json): provider, model, chat defaults and more.");

        branch.AddCommand<SettingsShowCommand>("show")
            .WithDescription("Display the global config, keyed by the names settings set takes.")
            .WithExample(["settings", "show"])
            .WithExample(["settings", "show", "--json"]);

        branch.AddCommand<SettingsToolsCommand>("tools")
            .WithDescription("List the chat tools new chats start with on or off (repl.plugins, repl.disabledTools).")
            .WithExample(["settings", "tools"])
            .WithExample(["settings", "tools", "--json"]);

        branch.AddCommand<SettingsSetCommand>("set")
            .WithDescription("Set one global config field by dotted key. Run with no arguments to list valid keys.")
            .WithExample(["settings", "set"])
            .WithExample(["settings", "set", "sampling.temperature", "0.7"])
            .WithExample(["settings", "set", "repl.noBanner", "true"])
            .WithExample(["settings", "set", "sampling.temperature", "\"\""])
            .WithExample(["settings", "set", "--project", "provider.headers.x-litellm-tags", "payments-api"]);

        branch.AddCommand<SettingsTrustCommand>("trust")
            .WithDescription("Review and approve this project's .fuseraft/settings.json; its settings aren't used until you do, or after it changes.")
            .WithExample(["settings", "trust"])
            .WithExample(["settings", "trust", "--revoke"]);
    });

    cfg.AddCommand<PluginsCommand>("plugins")
        .WithDescription("List the tools agents can use, grouped by plugin.")
        .WithExample(["plugins"])
        .WithExample(["plugins", "--plugin", "Git"]);

    cfg.AddBranch("log", branch =>
    {
        branch.SetDescription("Read fuseraft's logs: runs, chats, prompt caching, audit.");

        branch.AddCommand<LogEventsCommand>("events")
            .WithDescription("View orchestration event logs (.fuseraft/sessions/{id}/events.jsonl).")
            .WithExample(["log", "events"])
            .WithExample(["log", "events", "--last", "50"])
            .WithExample(["log", "events", "--event", "session_error"])
            .WithExample(["log", "events", "--session", "abc123"]);

        branch.AddCommand<LogReplCommand>("repl")
            .WithDescription("View REPL event logs, one file per session (.fuseraft/logs/repl_events/{session_id}.jsonl).")
            .WithExample(["log", "repl"])
            .WithExample(["log", "repl", "--last", "50"])
            .WithExample(["log", "repl", "--event", "command"])
            .WithExample(["log", "repl", "--session", "abc123"]);

        branch.AddCommand<LogCacheCommand>("cache")
            .WithDescription("Summarize how much of each REPL request the provider's prompt cache served, and why the rest missed.")
            .WithExample(["log", "cache"])
            .WithExample(["log", "cache", "--all"])
            .WithExample(["log", "cache", "--session", "abc123"]);

        branch.AddCommand<LogAppCommand>("app")
            .WithDescription("View the application log (.fuseraft/logs/app.log).")
            .WithExample(["log", "app"])
            .WithExample(["log", "app", "--last", "100"])
            .WithExample(["log", "app", "--level", "err"]);

        branch.AddCommand<LogAuditCommand>("audit")
            .WithDescription("View or verify the hash-chain governance audit log (.fuseraft/sessions/{id}/audit-chain.jsonl).")
            .WithExample(["log", "audit"])
            .WithExample(["log", "audit", "--session", "abc123"])
            .WithExample(["log", "audit", "--decision", "deny"])
            .WithExample(["log", "audit", "--verify"])
            .WithExample(["log", "audit", "--session", "abc123", "--verify"]);
    });

    cfg.AddCommand<GovernCommand>("govern")
        .WithDescription("A Claude Code PreToolUse hook that applies fuseraft's policy (sandbox, secret deny rules, shell policy) and audits refusals.")
        .WithExample(["govern"])
        .WithExample(["govern", "--policy", "policy.json"]);

    cfg.AddCommand<SchemaCommand>("schema")
        .WithDescription("Print the JSON Schema for team files, for editor completion and checks.")
        .WithExample(["schema"])
        .WithExample(["schema", "--output", "team.schema.json"]);

    cfg.AddCommand<UpdateCommand>("update")
        .WithDescription("Update fuseraft to the latest release.")
        .WithExample(["update"])
        .WithExample(["update", "--check"]);

    cfg.AddCommand<fuseraft.Cli.Commands.Uninstall.UninstallCommand>("uninstall")
        .WithDescription("Remove fuseraft. --purge also removes your data (~/.fuseraft) and saved API keys.")
        .WithExample(["uninstall"])
        .WithExample(["uninstall", "--purge"])
        .WithExample(["uninstall", "--dry-run", "--purge"]);

    cfg.AddCommand<KeychainCommand>("keychain")
        .WithDescription("Manage the fuseraft API key in the OS keychain (bidirectional sync with the VS Code extension).")
        .IsHidden();

});

try
{
    if (completionArgs is not null)
    {
        var captured = new StringWriter();
        var capture = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No, ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No, Out = new AnsiConsoleOutput(captured),
        });
        capture.Profile.Width = 1_000_000;
        app.Configure(cfg => cfg.Settings.Console = capture);
        if (app.Run(args) != 0) return 0;
        var xml = captured.ToString();
        if (fuseraft.Cli.Completion.ShellCompletion.Answer(completionArgs, xml, Console.Out))
            fuseraft.Cli.Completion.ShellCompletion.Save(version, xml);
        return 0;
    }
    return app.Run(args);
}
finally
{
    await Log.CloseAndFlushAsync();
}

static void ConfigureConsoleEncoding()
{
    try { Console.OutputEncoding = Encoding.UTF8; }
    catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { }

    try { Console.InputEncoding = Encoding.UTF8; }
    catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException) { }
}
