using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Serve;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Commands;

public sealed class ServeSettings : CommandSettings
{
    [CommandOption("-c|--config")]
    [Description("Path to the team file. Defaults to .fuseraft/config/orchestration.yaml.")]
    public string? ConfigPath { get; set; }

    [CommandOption("--work-dir")]
    [Description("Working directory for the daemon's whole lifetime (one daemon serves one project). Falls back to the team file's security.fileSystemSandboxPath, then the current directory.")]
    public string? WorkDir { get; set; }

    [CommandOption("--http-port")]
    [Description("Port for the MCP (streamable-HTTP) endpoint. Other agents need a stable address to configure, unlike a human reading a printed URL, so this defaults to a fixed-per-project (not OS-assigned ephemeral) port derived from the project path, so two daemons for two different projects don't collide on the same default port.")]
    public int? HttpPort { get; set; }

    [CommandOption("--bind")]
    [Description("Address the MCP and attach WebSocket endpoints listen on: 'localhost' (default), an interface IP, or 0.0.0.0 for every interface. Anything but loopback requires FUSERAFT_SERVE_TOKEN; clients send it as 'Authorization: Bearer <token>'.")]
    [DefaultValue("localhost")]
    public string Bind { get; set; } = "localhost";

    [CommandOption("--tokens-file")]
    [Description("A file of named bearer tokens, one 'name token' per line ('#' starts a comment), so each client gets its own and one can be revoked without the others. Re-read when it changes; a revoked token's connections are closed. Must be readable only by you (chmod 600). Works alongside FUSERAFT_SERVE_TOKEN.")]
    public string? TokensFile { get; set; }

    [CommandOption("--tls-cert")]
    [Description("Serve the MCP, attach WebSocket and A2A endpoints over TLS (https://, wss://) with this certificate: a PEM file (key in --tls-key, or in the same file) or a .pfx/.p12 (password from FUSERAFT_SERVE_TLS_PASSWORD). The daemon prints its SHA-256 fingerprint for clients that pin a self-signed certificate.")]
    public string? TlsCert { get; set; }

    [CommandOption("--tls-key")]
    [Description("The PEM private key for --tls-cert, when it isn't in the certificate file.")]
    public string? TlsKey { get; set; }

    [CommandOption("--reconnect-grace")]
    [Description("Seconds a task's approval waits for its client to reconnect after the connection drops, before --unattended-policy decides. Applies to WebSocket clients that send a Fuseraft-Client-Id header (fuseraft-web does). Default 60; 0 decides at once.")]
    [DefaultValue(60)]
    public int ReconnectGrace { get; set; } = 60;

    [CommandOption("--socket")]
    [Description("Path to the Unix domain socket `fuseraft attach` connects to. Defaults to ~/.fuseraft/run/<project-hash>.sock.")]
    public string? Socket { get; set; }

    [CommandOption("--unattended-policy")]
    [Description("Policy for mutating tool calls (shell/write/git-push/etc.) when no human is attached: 'deny' (default — a task dispatched by another agent with nobody watching is denied) or 'allow' (auto-approve, matching CI-style unattended runs).")]
    [DefaultValue("deny")]
    public string UnattendedPolicy { get; set; } = "deny";

    [CommandOption("--auto-objective")]
    [Description("Objective ID (e.g. OBJ-0001, from `fuseraft objective list`) whose RemainingTasks the daemon pulls from and runs on its own whenever idle, instead of only running tasks it's explicitly dispatched. Repeatable. Off by default — an objective is never worked automatically just because it exists.")]
    public string[]? AutoObjective { get; set; }

    [CommandOption("--a2a")]
    [Description("Also host the config's agents over A2A, one endpoint per agent, so a fuseraft team on another machine can add them as RemoteAgent members. Each call runs only that agent (its instructions and tools, under --unattended-policy), not this team's routing or validators.")]
    public bool A2A { get; set; }

    [CommandOption("--a2a-port")]
    [Description("Port for the A2A endpoints. Defaults to the MCP port + 1.")]
    public int? A2APort { get; set; }

    [CommandOption("--a2a-bind")]
    [Description("Address the A2A endpoints listen on: 'localhost' (default), an interface IP, or 0.0.0.0 for every interface. Anything but loopback requires FUSERAFT_A2A_TOKEN or --a2a-tokens-file; callers send it as 'Authorization: Bearer <token>'.")]
    [DefaultValue("localhost")]
    public string A2ABind { get; set; } = "localhost";

    [CommandOption("--a2a-tokens-file")]
    [Description("A file of named bearer tokens for the A2A endpoints, in the --tokens-file format, so each caller gets its own and can't continue another's conversations. Re-read when it changes. Must be readable only by you (chmod 600). A 'read' token is refused, since every A2A call runs an agent. Works alongside FUSERAFT_A2A_TOKEN.")]
    public string? A2ATokensFile { get; set; }

    [CommandOption("--a2a-isolate")]
    [Description("Run each A2A caller's agents in a container of its own (podman or docker, Linux only), with its own clone of the project's current branch and its own fuseraft home folder, so callers can't see each other's files or yours. What a caller's agents change stays in its clone. Needs a token per caller (--a2a-tokens-file).")]
    public bool A2AIsolate { get; set; }

    [CommandOption("--a2a-image")]
    [Description("The image --a2a-isolate runs callers in. It needs git and whatever the project builds with. Default: the project's dev container image, else a general one without language toolchains.")]
    public string? A2AImage { get; set; }

    [CommandOption("--a2a-agent")]
    [Description("Agent to host over A2A. Repeatable. Defaults to every agent in the config that isn't itself a RemoteAgent.")]
    public string[]? A2AAgent { get; set; }
}

/// <summary>
/// Starts a long-lived idle-mode daemon: builds the agent team once, then waits for a human
/// (<c>fuseraft attach</c>) or another agent (MCP <c>dispatch_task</c>) to give it work, instead
/// of exiting after a single task the way <c>fuseraft run</c> does. See
/// <see cref="fuseraft.Cli.Serve.ServeHost"/> for the daemon's lifecycle.
/// </summary>
public sealed class ServeCommand(ILoggerFactory loggerFactory, PluginRegistry pluginRegistry, ISessionStore sessionStore)
    : AsyncCommand<ServeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ServeSettings settings, CancellationToken cancellationToken)
    {
        var configPath = Path.GetFullPath(settings.ConfigPath ?? ".fuseraft/config/orchestration.yaml");
        if (!File.Exists(configPath))
        {
            AnsiConsole.MarkupLine($"[red]✗ Config not found:[/] {Markup.Escape(configPath)}");
            return 1;
        }

        if (settings.TlsKey is not null && settings.TlsCert is null)
        {
            AnsiConsole.MarkupLine("[red]✗[/] --tls-key needs --tls-cert.");
            return 1;
        }
        if (settings.ReconnectGrace < 0)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] --reconnect-grace must be 0 or more seconds, got {settings.ReconnectGrace}.");
            return 1;
        }
        // Loaded before --work-dir changes directory, so relative paths mean what they meant on the command line.
        var tokensFile = settings.TokensFile is null ? null : Path.GetFullPath(settings.TokensFile);
        var a2aTokensFile = settings.A2ATokensFile is null ? null : Path.GetFullPath(settings.A2ATokensFile);
        if (a2aTokensFile is not null && !settings.A2A)
        {
            AnsiConsole.MarkupLine("[red]✗[/] --a2a-tokens-file needs --a2a.");
            return 1;
        }
        if (settings.A2AIsolate && !settings.A2A || settings.A2AImage is not null && !settings.A2AIsolate)
        {
            AnsiConsole.MarkupLine(settings.A2AIsolate ? "[red]✗[/] --a2a-isolate needs --a2a." : "[red]✗[/] --a2a-image needs --a2a-isolate.");
            return 1;
        }
        System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null;
        if (settings.TlsCert is not null)
        {
            try
            {
                certificate = ServeTls.Load(Path.GetFullPath(settings.TlsCert),
                    settings.TlsKey is null ? null : Path.GetFullPath(settings.TlsKey),
                    Environment.GetEnvironmentVariable(ServeTls.PasswordVariable));
            }
            catch (InvalidOperationException ex)
            {
                AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(ex.Message)}");
                return 1;
            }
        }

        // Mirrors RunCommand's ResolveWorkDir: an explicit --work-dir wins, otherwise fall back
        // to the config's own declared sandbox path rather than silently keeping the launch-time
        // CWD, so a config's relative paths (checkpoint, validation, ChangeTracker) resolve the
        // same way they would under `fuseraft run`.
        var workDir = RunCommand.ResolveWorkDir(settings.WorkDir, configPath, loggerFactory.CreateLogger<ServeCommand>());
        if (workDir is not null)
        {
            if (!Directory.Exists(workDir))
            {
                AnsiConsole.MarkupLine($"[red]✗ Work directory not found:[/] {Markup.Escape(workDir)}");
                return 1;
            }
            Directory.SetCurrentDirectory(workDir);
        }

        var unattendedAllow = settings.UnattendedPolicy.Equals("allow", StringComparison.OrdinalIgnoreCase);
        if (!unattendedAllow && !settings.UnattendedPolicy.Equals("deny", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine($"[red]✗ --unattended-policy must be 'deny' or 'allow', got:[/] {Markup.Escape(settings.UnattendedPolicy)}");
            return 1;
        }

        // Fail fast on a missing/invalid provider key — the same check `fuseraft run` makes —
        // rather than letting the daemon report "Idle, ready" and only discovering the problem
        // deep inside the first dispatched task.
        OrchestrationConfig config;
        try
        {
            config = OrchestratorConfigLoader.LoadConfig(configPath);
            await ApiKeyValidator.ValidateApiKeysAsync(config);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ API key validation failed:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }

        // Honor the config's Checkpoint.Mode/Path exactly like `fuseraft run` does — without
        // this, a config that asks for in-memory-only sessions would still have every dispatched
        // task's full history persisted to the global session store.
        var activeStore = RunCommand.BuildActiveStore(configPath, loggerFactory, sessionStore);

        var projectSlug = FuseraftPaths.ProjectSlug(Directory.GetCurrentDirectory());
        var httpPort    = settings.HttpPort ?? FuseraftPaths.DefaultDaemonHttpPort(projectSlug);

        var http = new ServeHttpOptions(settings.Bind, httpPort, Environment.GetEnvironmentVariable(ServeHttpHost.TokenVariable), certificate,
            tokensFile);
        if (ServeHttpHost.Validate(http) is { } httpProblem)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(httpProblem)}");
            return 1;
        }

        ServeA2AOptions? a2a = null;
        if (settings.A2A)
        {
            a2a = new ServeA2AOptions(
                settings.A2ABind, settings.A2APort ?? httpPort + 1,
                Environment.GetEnvironmentVariable(ServeA2AHost.TokenVariable),
                settings.A2AAgent ?? [], certificate, a2aTokensFile,
                settings.A2AIsolate ? new ServeA2AIsolation(settings.A2AImage) : null);
            // Checked before the team is built, which can take a while and start MCP servers.
            string? problem;
            try
            {
                problem = ServeA2AHost.Validate(a2a)
                    ?? (ServeA2AHost.SelectAgents(config.Agents, a2a.AgentNames).Count == 0
                        ? "--a2a: the config has no local agents to host." : null);
            }
            catch (InvalidOperationException ex) { problem = ex.Message; }
            if (problem is not null)
            {
                AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(problem)}");
                return 1;
            }
        }

        var host = new ServeHost(
            loggerFactory, pluginRegistry, activeStore,
            configPath, http, settings.Socket, unattendedAllow,
            settings.AutoObjective ?? [], a2a, TimeSpan.FromSeconds(settings.ReconnectGrace));

        try
        {
            return await host.RunAsync();
        }
        catch (InvalidOperationException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ Failed to start daemon:[/] {Markup.Escape(ex.Message)}");
            return 1;
        }
    }
}
