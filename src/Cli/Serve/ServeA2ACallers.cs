using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using fuseraft.Core;
using fuseraft.Infrastructure.Http;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Serve;

/// <summary>How <c>--a2a-isolate</c> runs each caller's container; <see cref="Image"/> empty uses the project's dev container image.</summary>
public sealed record ServeA2AIsolation(string? Image = null, string? Runtime = null);

/// <summary>
/// Runs a separate <c>fuseraft serve --a2a</c> in a container for each A2A caller, and forwards the caller's calls to it.
/// A caller's container has its own clone of the project and its own home folder, and sees nothing else of this machine
/// but copies of the team's files. The team's keys stay here: the container has placeholders, and <see cref="ServeA2AKeyGateway"/>.
/// </summary>
/// <remarks>
/// The host never runs git in a caller's clone: an agent can write its <c>.git/config</c>, which can name programs for git to run.
/// </remarks>
internal sealed class ServeA2ACallers : IAsyncDisposable
{
    internal const string Label = "fuseraft.a2a";
    private  const int    InnerPort = 8080;

    // Clones on the first start. Later, takes the project's new commits when the caller has nothing of its own to lose.
    internal const string StartScript =
        """
        set -e
        command -v git >/dev/null || { echo "the image has no git" >&2; exit 1; }
        if [ ! -e /work/.git ]; then
          git clone --quiet /fuseraft/project.git /work
        elif [ -z "$(git -C /work status --porcelain --untracked-files=no)" ]; then
          git -C /work pull --quiet --ff-only >/dev/null 2>&1 || true
        fi
        cd /work
        git config user.name >/dev/null || git config user.name "$FUSERAFT_CALLER"
        git config user.email >/dev/null || git config user.email "$FUSERAFT_CALLER@a2a.invalid"
        mkdir -p "$HOME/.fuseraft"
        cp /fuseraft/config/.settings.json "$HOME/.fuseraft/settings.json"
        cd "/work/$FUSERAFT_SUBFOLDER"
        exec "$@"
        """;

    private static readonly string[] ProxyVariables =
        ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "FTP_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "ftp_proxy", "no_proxy"];

    private sealed class Caller(ServeToken token)
    {
        public ServeToken Token { get; } = token;
        public Task<Instance>? Start;
        public int Active;
        public DateTimeOffset LastUsed;
    }

    private sealed record Instance(string Name, Uri Address, string Secret, ServeA2AKeyGateway Gateway, string Run);

    private readonly ServeA2AWorkspace _workspace;
    private readonly ServeTokens _tokens;
    private readonly ContainerRuntime _runtime;
    private readonly string _image;
    private readonly string _root;
    private readonly string _runRoot;
    private readonly IReadOnlyList<string> _agents;
    private readonly bool _unattendedAllow;
    private readonly ILogger _logger;
    private readonly Action<string> _notify;
    private readonly ContainerOwners _owners;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Caller> _callers = [];
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _sweeper;
    // A call lasts as long as the agent works; the caller hanging up is what ends one early.
    private readonly HttpClient _http;

    internal static TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(5);
    internal static TimeSpan ReadyTimeout  { get; set; } = TimeSpan.FromMinutes(2);

    private ServeA2ACallers(ServeA2AWorkspace workspace, ServeTokens tokens, ContainerRuntime runtime, string image, string root, string runRoot,
        IReadOnlyList<string> agents, bool unattendedAllow, ILogger logger, Action<string> notify, HttpMessageHandler? handler, TimeProvider? time,
        ContainerOwners owners)
    {
        _runRoot = runRoot;
        _owners = owners;
        _workspace = workspace; _tokens = tokens; _runtime = runtime; _image = image; _root = root; _agents = agents;
        _unattendedAllow = unattendedAllow; _logger = logger; _notify = notify; _time = time ?? TimeProvider.System;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _sweeper = SweepAsync();
    }

    public string Image => _image;
    public string Runtime => _runtime.Program;
    public ServeA2AKeys Keys => _workspace.Keys;

    /// <summary>Where each caller's clone and home folder are kept.</summary>
    public string Root => _root;

    /// <summary>Finds the container runtime and pulls the image, so a caller's first call waits for neither. Throws <see cref="InvalidOperationException"/> when it can't.</summary>
    public static async Task<ServeA2ACallers> CreateAsync(
        ServeA2AWorkspace workspace, ServeA2AIsolation isolation, ServeTokens tokens, IReadOnlyList<string> agents, string root,
        bool unattendedAllow, ILogger logger, Action<string> notify,
        IContainerCli? cli = null, HttpMessageHandler? handler = null, TimeProvider? time = null, string? runRoot = null, ContainerOwners? owners = null)
    {
        if (!OperatingSystem.IsLinux())
            throw new InvalidOperationException("--a2a-isolate runs this fuseraft inside a Linux container, so it needs a Linux host.");
        if (root.Contains(',') || root.Contains(':'))
            throw new InvalidOperationException($"--a2a-isolate can't mount {root}: its path has a comma or a colon.");
        var (image, reason, general) = SandboxImages.Choose(isolation.Image, workspace.Repository);
        try
        {
            var runtime = await ContainerRuntime.PickAsync(cli ?? new ProcessContainerCli(), isolation.Runtime);
            owners ??= ContainerOwners.Default;
            if (runtime.OldFormatNotice(await runtime.ReapAsync(Label, owners)) is { } notice) notify(notice);
            await runtime.EnsureImageAsync(image, () => notify($"Pulling {image} for A2A callers. The first pull can take a few minutes."));
            if (general)
                notify($"A2A callers run in {image}, a general image without language toolchains ({reason}). Choose one with --a2a-image.");
            CreatePrivate(root);
            return new ServeA2ACallers(workspace, tokens, runtime, image, root, runRoot ?? FuseraftPaths.GlobalRunRoot, agents, unattendedAllow, logger, notify, handler, time, owners);
        }
        catch (ContainerSandboxException ex) { throw new InvalidOperationException(ex.Message, ex); }
    }

    /// <summary>Sends an authenticated caller's request for <paramref name="agent"/> to its own container, starting one if it has none.</summary>
    public async Task ForwardAsync(HttpContext ctx, string agent)
    {
        var token = ServeTokens.Of(ctx) ?? throw new InvalidOperationException("A contained A2A call needs an authenticated caller.");
        using var body = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);

        var caller = Enter(token);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var start = StartOf(caller);
                Instance instance;
                // The start goes on without this call: it's the caller's next one's too.
                try { instance = await start.WaitAsync(ctx.RequestAborted); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ctx.RequestAborted.IsCancellationRequested)
                {
                    Forget(caller, start);
                    _logger.LogError(ex, "Couldn't start {Caller}'s container", token.Name);
                    _notify($"Couldn't start {token.Name}'s container: {ex.Message}");
                    await FailAsync(ctx, "The container for this caller couldn't start. The daemon's output says why.");
                    return;
                }

                try
                {
                    await SendAsync(ctx, instance, agent, body);
                    return;
                }
                catch (Exception ex) when (NeverConnected(ex) && attempt == 0 && !ctx.Response.HasStarted)
                {
                    // It never got the call, so a new container can take it.
                    _logger.LogWarning(ex, "{Caller}'s container stopped answering; starting another", token.Name);
                    await StopAsync(caller, start);
                }
                catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException && !ctx.Response.HasStarted)
                {
                    _logger.LogWarning(ex, "{Caller}'s container ended during a call", token.Name);
                    await FailAsync(ctx, "The container for this caller ended during the call.");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { }
        finally { Leave(caller); }
    }

    // podman's and docker's port forwarders accept a connection before anything in the container listens, then drop it;
    // SocketsHttpHandler lets that out of its connect as a bare SocketException.
    private static bool NeverConnected(Exception ex) =>
        ex is SocketException or HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError };

    private async Task SendAsync(HttpContext ctx, Instance instance, string agent, MemoryStream body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(instance.Address, "/" + Uri.EscapeDataString(agent)))
        {
            Content = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length),
        };
        if (ctx.Request.ContentType is { } type) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        foreach (var (name, values) in ctx.Request.Headers)
            if (name.StartsWith("A2A-", StringComparison.OrdinalIgnoreCase) || name.Equals("Accept", StringComparison.OrdinalIgnoreCase))
                request.Headers.TryAddWithoutValidation(name, (IEnumerable<string>)values);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", instance.Secret);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
        ctx.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType is { } contentType) ctx.Response.ContentType = contentType.ToString();
        await response.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    private static async Task FailAsync(HttpContext ctx, string message)
    {
        ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
        await ctx.Response.WriteAsync(message);
    }

    private static string KeyOf(ServeToken token) => $"{token.Name}-{token.Fingerprint[..16].ToLowerInvariant()}";

    private Caller Enter(ServeToken token)
    {
        lock (_lock)
        {
            if (!_callers.TryGetValue(KeyOf(token), out var caller)) _callers[KeyOf(token)] = caller = new Caller(token);
            caller.Active++;
            return caller;
        }
    }

    private void Leave(Caller caller)
    {
        lock (_lock)
        {
            caller.Active--;
            caller.LastUsed = _time.GetUtcNow();
        }
    }

    private Task<Instance> StartOf(Caller caller)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
            return caller.Start ??= Task.Run(() => StartAsync(caller.Token));
        }
    }

    private bool Forget(Caller caller, Task<Instance> start)
    {
        lock (_lock)
        {
            if (caller.Start != start) return false;
            caller.Start = null;
            return true;
        }
    }

    private async Task<Instance> StartAsync(ServeToken token)
    {
        var folder = Path.Combine(_root, KeyOf(token));
        var work   = Path.Combine(folder, "work");
        var home   = Path.Combine(folder, "home");
        foreach (var path in new[] { folder, work, home }) CreatePrivate(path);
        await _workspace.StageAsync(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "config", ".settings.json"), _workspace.Settings.ToJsonString());

        var name   = $"fuseraft-a2a-{Guid.NewGuid():N}"[..28];
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _notify($"Starting a container for A2A caller {token.Name}");
        // Not under the caller's folder: a socket's path has to be short.
        var socketFolder = Path.Combine(_runRoot, name);
        CreatePrivate(socketFolder);
        ServeA2AKeyGateway? gateway = null;
        try
        {
            gateway = await ServeA2AKeyGateway.StartAsync(Path.Combine(socketFolder, "keys.sock"), _workspace.Keys, _logger);
            _owners.Started(name);
            var run = await _runtime.RunAsync(
                RunArgs(name, token.Name, folder, socketFolder, gateway.Placeholders, await _runtime.UserArgsAsync()), 120,
                new Dictionary<string, string> { [ServeA2AHost.TokenVariable] = secret });
            if (run.ExitCode != 0)
                throw new ContainerSandboxException($"{_runtime.Program} couldn't start {_image}: {ContainerRuntime.Tail(run.Stderr)}");

            var port = await _runtime.RunAsync(["port", name, $"{InnerPort}/tcp"], 20);
            var bound = port.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (port.ExitCode != 0 || bound is null || !Uri.TryCreate("http://" + bound, UriKind.Absolute, out var address))
                throw new ContainerSandboxException($"The container stopped as it started: {await LogsAsync(name)}");

            var instance = new Instance(name, address, secret, gateway, socketFolder);
            await WaitUntilReadyAsync(instance);
            return instance;
        }
        catch
        {
            await _runtime.RemoveAsync(name, _owners);
            if (gateway is not null) await gateway.DisposeAsync();
            DeleteFolder(socketFolder);
            throw;
        }
    }

    internal List<string> RunArgs(string name, string caller, string folder, string socketFolder,
        IReadOnlyDictionary<string, string> placeholders, IReadOnlyList<string> userArgs)
    {
        var (binary, program) = Self();
        // label=disable as in ContainerShell: relabelling would rewrite the SELinux label on fuseraft's own program.
        List<string> args = ["run", "-d", "--init", "--name", name,
            "--label", $"{Label}=1", "--label", $"{ContainerRuntime.OwnerLabel}={_owners.Label}",
            "--security-opt", "label=disable", "--security-opt", "no-new-privileges", "--cap-drop", "ALL", "--pids-limit", "4096",
            "-p", $"127.0.0.1::{InnerPort}"];
        args.AddRange(userArgs);
        args.AddRange(["--mount", $"type=bind,source={Path.Combine(folder, "work")},target=/work",
            "--mount", $"type=bind,source={Path.Combine(folder, "home")},target=/home/fuseraft",
            "--mount", $"type=bind,source={Path.Combine(folder, "config")},target=/fuseraft/config,readonly",
            "--mount", $"type=bind,source={Path.Combine(folder, "project.git")},target=/fuseraft/project.git,readonly",
            "--mount", $"type=bind,source={socketFolder},target=/fuseraft/run,readonly",
            "--mount", $"type=bind,source={binary},target={(Directory.Exists(binary) ? "/fuseraft/bin" : program)},readonly"]);
        args.AddRange(["-e", "HOME=/home/fuseraft", "-e", $"FUSERAFT_CALLER={caller}", "-e", $"FUSERAFT_SUBFOLDER={_workspace.Subfolder}"]);
        foreach (var (variable, placeholder) in placeholders) args.AddRange(["-e", $"{variable}={placeholder}"]);
        args.AddRange(["-e", $"{KeyGatewayHandler.SocketVariable}=/fuseraft/run/keys.sock"]);
        // podman and docker pass the host's proxy settings on, and those can hold a password.
        foreach (var proxy in ProxyVariables) args.AddRange(["-e", $"{proxy}="]);
        // By name only: the value comes from the environment the CLI runs in, and never shows in a process list.
        foreach (var variable in _workspace.Keys.Plain.Append(ServeA2AHost.TokenVariable)) args.AddRange(["-e", variable]);
        args.AddRange(["-w", "/work", "--entrypoint", "sh", _image, "-c", StartScript, "fuseraft-a2a",
            program, "serve", "--config", "/fuseraft/config/" + _workspace.ConfigFile, "--http-port", "8081",
            "--a2a", "--a2a-bind", "0.0.0.0", "--a2a-port", $"{InnerPort}", "--unattended-policy", _unattendedAllow ? "allow" : "deny"]);
        foreach (var agent in _agents) args.AddRange(["--a2a-agent", agent]);
        return args;
    }

    // A release is one file that needs nothing from the image; a build from source is a folder that needs its .NET runtime.
    private static (string Source, string Program) Self() =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "fuseraft.dll"))
            ? (AppContext.BaseDirectory.TrimEnd('/'), "/fuseraft/bin/fuseraft")
            : (System.Environment.ProcessPath!, "/fuseraft/fuseraft");

    private async Task WaitUntilReadyAsync(Instance instance)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(ReadyTimeout);
        var card = new Uri(instance.Address, $"/{Uri.EscapeDataString(_agents[0])}/.well-known/agent-card.json");
        while (true)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, card);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", instance.Secret);
                using var response = await _http.SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException) { /* not listening yet */ }
            catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
            {
                throw new ContainerSandboxException($"The agents weren't ready after {ReadyTimeout.TotalSeconds:0} seconds: {await LogsAsync(instance.Name)}");
            }

            var state = await _runtime.RunAsync(["inspect", "--format", "{{.State.Running}}", instance.Name], 20);
            if (state.Stdout.Trim() == "false")
                throw new ContainerSandboxException($"The container stopped as it started: {await LogsAsync(instance.Name)}");
            try { await Task.Delay(200, timeout.Token); }
            catch (OperationCanceledException) when (!_stopping.IsCancellationRequested) { /* reported above */ }
        }
    }

    private async Task<string> LogsAsync(string name)
    {
        var logs = await _runtime.RunAsync(["logs", "--tail", "20", name], 20);
        return ContainerRuntime.Tail(logs.Stdout + "\n" + logs.Stderr);
    }

    // A revoked token's container ends even mid-call; an idle one when its conversations would have been forgotten anyway.
    private async Task SweepAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try { await Task.Delay(SweepInterval, _stopping.Token); }
            catch (OperationCanceledException) { return; }

            List<(Caller Caller, Task<Instance> Start)> done;
            lock (_lock)
            {
                var now = _time.GetUtcNow();
                done = [.. _callers.Values
                    .Where(c => c.Start is { IsCompleted: true }
                        && (!_tokens.IsValid(c.Token) || c.Active == 0 && now - c.LastUsed > ServeA2AHost.SessionIdleTimeout))
                    .Select(c => (c, c.Start!))];
            }
            foreach (var (caller, start) in done)
            {
                _notify($"Stopping A2A caller {caller.Token.Name}'s container ({(_tokens.IsValid(caller.Token) ? "idle" : "its token was removed")})");
                await StopAsync(caller, start);
            }
        }
    }

    private async Task StopAsync(Caller caller, Task<Instance> start)
    {
        if (!Forget(caller, start)) return;
        try
        {
            var instance = await start;
            await _runtime.RemoveAsync(instance.Name, _owners);
            await instance.Gateway.DisposeAsync();
            DeleteFolder(instance.Run);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Couldn't remove {Caller}'s container", caller.Token.Name); }
    }

    public async ValueTask DisposeAsync()
    {
        List<(Caller Caller, Task<Instance> Start)> running;
        lock (_lock)
        {
            if (_stopping.IsCancellationRequested) return;
            _stopping.Cancel();
            running = [.. _callers.Values.Where(c => c.Start is not null).Select(c => (c, c.Start!))];
        }
        await _sweeper;
        await Task.WhenAll(running.Select(r => StopAsync(r.Caller, r.Start)));
        _http.Dispose();
    }

    private static void DeleteFolder(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only an unused socket */ }
    }

    private static void CreatePrivate(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
