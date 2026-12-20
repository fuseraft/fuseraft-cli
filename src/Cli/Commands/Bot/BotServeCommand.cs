using System.ComponentModel;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Spectre.Console.Cli;
using fuseraft.Cli.Bots;
using fuseraft.Cli.Protocol;
using fuseraft.Cli.Serve;
using fuseraft.Core;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

public sealed class BotServeSettings : BotSandboxSettings
{
    [CommandOption("--interval <SECONDS>")]
    [Description("Seconds between trigger checks. Default 60.")]
    [DefaultValue(60)]
    public int Interval { get; set; } = 60;

    [CommandOption("--http-port <PORT>")]
    [Description("Port for the dashboard API (GET /bots). Default: one derived from the project, next to fuseraft serve's.")]
    public int? HttpPort { get; set; }

    [CommandOption("--bind <ADDRESS>")]
    [Description("Address to listen on. Default 127.0.0.1. Anything else needs FUSERAFT_SERVE_TOKEN or --tokens-file.")]
    [DefaultValue("127.0.0.1")]
    public string Bind { get; set; } = "127.0.0.1";

    [CommandOption("--tokens-file <PATH>")]
    [Description("A file of named tokens, as for fuseraft serve: each client its own, read-only ones allowed.")]
    public string? TokensFile { get; set; }

    [CommandOption("--tls-cert <PATH>")]
    [Description("Serve HTTPS with this certificate (PEM or PFX), as for fuseraft serve.")]
    public string? TlsCert { get; set; }

    [CommandOption("--tls-key <PATH>")]
    [Description("The certificate's private key, for a PEM --tls-cert.")]
    public string? TlsKey { get; set; }
}

/// <summary>
/// <c>fuseraft bot serve</c>: runs the project's bots on this machine, as <c>bot tick --watch</c> does, and serves them
/// to a dashboard: fuseraft-web adds it like any daemon, and shows its bots, crew and inbox next to other machines'.
/// </summary>
public sealed class BotServeCommand(ILoggerFactory loggerFactory) : AsyncCommand<BotServeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotServeSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Interval < 10)
        {
            AnsiConsole.MarkupLine("[red]✗ --interval must be at least 10 seconds.[/]");
            return 1;
        }
        if (settings.TlsKey is not null && settings.TlsCert is null)
        {
            AnsiConsole.MarkupLine("[red]✗ --tls-key needs --tls-cert.[/]");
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
                AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
                return 1;
            }
        }

        var slug = FuseraftPaths.ProjectSlug(BotCli.ProjectRoot);
        var http = new ServeHttpOptions(settings.Bind, settings.HttpPort ?? DefaultPort(slug),
            Environment.GetEnvironmentVariable(ServeHttpHost.TokenVariable), certificate,
            settings.TokensFile is null ? null : Path.GetFullPath(settings.TokensFile));
        if (ServeHttpHost.Validate(http) is { } problem)
        {
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(problem)}[/]");
            return 1;
        }

        var app = Build(http, settings, BotCli.ProjectRoot);
        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch (IOException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ Couldn't listen on {Markup.Escape(settings.Bind)}:{http.Port}: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        var url = ServeHttpHost.LocalUrl(http, http.Port, webSocket: true, ServeHttpHost.AttachPath);
        AnsiConsole.MarkupLine($"[green]●[/] Serving this project's bots. Add [bold]{Markup.Escape(url)}[/] as a daemon in fuseraft-web to see them there.");
        if (certificate is not null) AnsiConsole.MarkupLine($"[dim]Certificate SHA-256: {ServeTls.Fingerprint(certificate)}[/]");
        AnsiConsole.MarkupLine($"[dim]Checking triggers every {settings.Interval}s. Ctrl+C stops.[/]");

        // SIGTERM (a service manager stopping it) reaches the web host, not the command's token: either one stops the loop.
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, app.Lifetime.ApplicationStopping);
        var ct = stopping.Token;
        var tick = new BotTickSettings
        {
            Watch = true, Interval = settings.Interval,
            Sandbox = settings.Sandbox, SandboxNetwork = settings.SandboxNetwork, SandboxImage = settings.SandboxImage,
        };
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await BotTickCommand.TickAsync(tick, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger<BotServeCommand>().LogWarning(ex, "A bot tick failed");
                    AnsiConsole.MarkupLine($"[yellow]⚠ A tick failed: {Markup.Escape(ex.Message)}[/]");
                }
                try { await Task.Delay(TimeSpan.FromSeconds(settings.Interval), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
        return 0;
    }

    /// <summary>Next to <c>fuseraft serve</c>'s port and its A2A port, so all three can run for one project.</summary>
    internal static int DefaultPort(string slug) => FuseraftPaths.DefaultDaemonHttpPort(slug) + 2;

    internal static WebApplication Build(ServeHttpOptions http, BotSandboxSettings sandbox, string root)
    {
        var tokens  = http.CreateTokens();
        var builder = WebApplication.CreateSlimBuilder([]);
        ServeTls.Listen(builder.WebHost, ServeA2AHost.UrlHost(http.Bind), http.Port, http.Certificate);
        builder.Logging.ClearProviders();

        var app = builder.Build();
        if (ServeA2AHost.IsLoopback(http.Bind)) app.Use(ServeHttpHost.RequireLoopbackHost);
        if (tokens.Required) app.Use(tokens.Require());
        app.UseWebSockets();
        app.Map(ServeHttpHost.AttachPath, AttachAsync);
        BotHttpEndpoints.Map(app, root, (bot, store, message, ct) =>
        {
            var waker = new BotWaker(BotWaker.DefaultLauncher(_ => { }))
            {
                ReplArgs = sandbox.ReplArgs(),
                Progress = line => AnsiConsole.MarkupLine($"[dim]{DateTime.Now:HH:mm:ss} {Markup.Escape(line)}[/]"),
            };
            return waker.WakeAsync(bot, store, new BotWakeRequest("a person (dashboard)", message), ct,
                () => BotWorktree.EnsureAsync(bot, store, BotTriggers.DefaultRunner, ct));
        });
        return app;
    }

    // A dashboard that knows daemons connects here first: this one says hello as a bots-only daemon and turns tasks away,
    // so it lists like any other, and its bots come from GET /bots.
    private static async Task AttachAsync(HttpContext ctx)
    {
        if (ctx.Request.Headers.Origin.Count > 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
        await using var stream = new WebSocketLineStream(socket, ownsSocket: false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

        string clientId = ctx.Request.Headers[ServeAttachClients.ClientIdHeader].ToString() is { Length: > 0 } id && ServeAttachClients.IsValidId(id)
            ? id : Guid.NewGuid().ToString("N")[..12];
        await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "hello", protocolVersion = WireProtocol.Version, clientId,
            readOnly = ServeTokens.IsReadOnly(ctx.User), inFlight = (object?)null, pendingResults = Array.Empty<string>(),
            bots = true,
        }, WireProtocol.JsonOpts));
        // A dashboard stays attached; stopping the daemon ends the connection instead of waiting out Kestrel's grace period.
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted,
            ctx.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
        try
        {
            while (await reader.ReadLineAsync(ended.Token) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line) || Commands.Repl.ReplStdinPump.IsInterruptLine(line)) continue;
                await writer.WriteLineAsync(System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "error",
                    text = "This daemon runs bots only (fuseraft bot serve): it has no team to give tasks to. Its bots are on the Bots page.",
                }, WireProtocol.JsonOpts));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Net.WebSockets.WebSocketException) { }
    }
}
