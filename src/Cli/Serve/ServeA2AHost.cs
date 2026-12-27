using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using A2A;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using fuseraft.Core.Models.Agents;

namespace fuseraft.Cli.Serve;

/// <summary>
/// How <c>fuseraft serve --a2a</c> listens; <see cref="Token"/> comes from <see cref="ServeA2AHost.TokenVariable"/>,
/// <see cref="TokensFile"/> from <c>--a2a-tokens-file</c>, and with a <see cref="Certificate"/> it serves HTTPS.
/// </summary>
public sealed record ServeA2AOptions(
    string Bind, int Port, string? Token, IReadOnlyList<string> AgentNames, X509Certificate2? Certificate = null, string? TokensFile = null,
    ServeA2AIsolation? Isolation = null)
{
    /// <summary>Throws <see cref="InvalidOperationException"/> when <see cref="TokensFile"/> can't be used.</summary>
    public ServeTokens CreateTokens() => new(Token, TokensFile, "--a2a-tokens-file", ServeA2AHost.TokenVariable);
}

/// <summary>
/// Hosts a <c>fuseraft serve</c> daemon's agents over A2A, one endpoint per agent at
/// <c>/{agent}</c>, so a fuseraft team on another machine can add them as <c>RemoteAgent</c>
/// members. Each call runs just that agent — its own instructions and tools, under the daemon's
/// approval policy — not the team's routing or validators.
/// </summary>
public static class ServeA2AHost
{
    public const string TokenVariable = "FUSERAFT_A2A_TOKEN";

    /// <summary>How long an A2A conversation is kept after its last call.</summary>
    public static readonly TimeSpan SessionIdleTimeout = TimeSpan.FromHours(24);

    /// <summary>How many A2A conversations each hosted agent keeps per caller; past it, that caller's least recently used is forgotten.</summary>
    public const int MaxSessionsPerCaller = 1000;

    /// <summary>The agents to host: every local agent, or the named ones. Throws on a name the config doesn't have, or one that is itself remote.</summary>
    public static IReadOnlyList<AgentConfig> SelectAgents(IReadOnlyList<AgentConfig> agents, IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return [.. agents.Where(a => a.RemoteAgent is null && a.AcpAgent is null && a.Check is null)];

        return [.. names.Select(name =>
        {
            var agent = agents.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(
                    $"--a2a-agent '{name}' is not in the config. Agents: {string.Join(", ", agents.Select(a => a.Name))}.");
            return agent.RemoteAgent is not null
                ? throw new InvalidOperationException($"--a2a-agent '{name}' is itself a RemoteAgent; only local agents can be hosted.")
                : agent.AcpAgent is not null
                ? throw new InvalidOperationException($"--a2a-agent '{name}' is an acpAgent, another program; only fuseraft's own agents can be hosted.")
                : agent.Check is not null
                ? throw new InvalidOperationException($"--a2a-agent '{name}' is a check step, which runs a command, not a model; only agents can be hosted.")
                : agent;
        })];
    }

    /// <summary>Null when the options are usable, otherwise why not.</summary>
    public static string? Validate(ServeA2AOptions options)
    {
        if (options.Port is < 1 or > 65535) return $"--a2a-port must be between 1 and 65535, got {options.Port}.";
        ServeTokens tokens;
        try { tokens = options.CreateTokens(); }
        catch (InvalidOperationException ex) { return ex.Message; }
        if (options.Isolation is not null && !tokens.Required)
            return $"--a2a-isolate tells callers apart by their tokens. Give each its own with --a2a-tokens-file, or set {TokenVariable}.";
        return !IsLoopback(options.Bind) && !tokens.Any
            ? $"--a2a-bind {options.Bind} accepts connections from other machines, so callers must authenticate. " +
              $"Set {TokenVariable} to a secret, or give each caller its own with --a2a-tokens-file; " +
              "callers send it with RemoteAgent.Headers: { Authorization: \"Bearer <token>\" }."
            : null;
    }

    public static bool IsLoopback(string bind) =>
        bind.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(bind.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    /// <param name="agents">The built agents, each named after its config.</param>
    /// <param name="runGate">Taken around every call; the daemon's tasks share the same agents, working directory and session-scoped state.</param>
    public static WebApplication Build(
        ServeA2AOptions options,
        IReadOnlyList<(AgentConfig Config, AIAgent Agent)> agents,
        Func<string, CancellationToken, Task<IAsyncDisposable>> runGate) =>
        Build(options, options.CreateTokens(), [.. agents.Select(a => a.Config)],
            (builder, tokens) => Host(builder, tokens, agents, runGate),
            (app, config, path) => app.MapA2AJsonRpc(config.Name, path));

    /// <summary>The same endpoints with each caller's calls run in its own container, by <paramref name="callers"/>.</summary>
    internal static WebApplication Build(
        ServeA2AOptions options, ServeTokens tokens, IReadOnlyList<AgentConfig> agents, ServeA2ACallers callers) =>
        Build(options, tokens, agents, (_, _) => { },
            (app, config, path) => app.MapPost(path, (HttpContext ctx) => callers.ForwardAsync(ctx, config.Name)));

    private static WebApplication Build(
        ServeA2AOptions options, ServeTokens tokens, IReadOnlyList<AgentConfig> agents,
        Action<WebApplicationBuilder, ServeTokens> host, Action<WebApplication, AgentConfig, string> map)
    {
        var builder = WebApplication.CreateSlimBuilder([]);
        ServeTls.Listen(builder.WebHost, UrlHost(options.Bind), options.Port, options.Certificate);
        builder.Logging.ClearProviders();
        host(builder, tokens);

        var app = builder.Build();
        // With no token (loopback only, see Validate), nothing else stops a web page: the Host check refuses one
        // that rebinds its own domain to 127.0.0.1 (as ServeHttpHost does), and RefuseBrowserCalls a cross-site
        // call. They run before the forwarded headers, which such a page, being same-origin by then, could set
        // itself. With a token a page can't call at all, so a browser client that holds the token may.
        if (!tokens.Required)
        {
            app.Use(ServeHttpHost.RequireLoopbackHost);
            app.Use(RefuseBrowserCalls);
        }
        // A TLS proxy in front would otherwise get cards naming its plain-HTTP hop. Only proxies
        // on loopback are believed (the default), so a remote caller can't rewrite the URL.
        app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
        });
        if (tokens.Required)
        {
            app.Use(tokens.Require());
            app.Use(RefuseReadOnlyTokens);
        }

        foreach (var config in agents)
        {
            var path = "/" + Uri.EscapeDataString(config.Name);
            map(app, config, path);
            // Built per request so the card names the address the caller actually reached —
            // a bind of 0.0.0.0 says nothing about which of the machine's names that was.
            app.MapGet(path + "/.well-known/agent-card.json", (HttpContext ctx) =>
                Results.Json(Card(config, $"{ctx.Request.Scheme}://{ctx.Request.Host}{ctx.Request.PathBase}{path}"),
                    A2A.A2AJsonUtilities.DefaultOptions));
        }
        return app;
    }

    private static void Host(
        WebApplicationBuilder builder, ServeTokens tokens, IReadOnlyList<(AgentConfig Config, AIAgent Agent)> agents,
        Func<string, CancellationToken, Task<IAsyncDisposable>> runGate)
    {
        if (tokens.Required)
        {
            // Once a provider is registered, MAF refuses a call it gives no key for, instead of sharing one namespace.
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton<IsolationKeyProvider, TokenIsolationKeyProvider>();
        }

        foreach (var (config, agent) in agents)
        {
            // The session store is [Experimental] (MAAI001); without one the server forgets each
            // A2A context between calls, so a caller's multi-turn conversation starts over every time.
#pragma warning disable MAAI001
            builder.Services.AddKeyedSingleton<AgentSessionStore>(config.Name,
                new ExpiringAgentSessionStore(SessionIdleTimeout, MaxSessionsPerCaller));
#pragma warning restore MAAI001
            builder.AddA2AServer(new GatedAgent(agent, runGate));
        }
    }

    /// <summary>The <c>RemoteAgent.Url</c> a caller on this machine would use for an agent.</summary>
    public static string AgentUrl(ServeA2AOptions options, string agentName, int boundPort) =>
        $"{(options.Certificate is null ? "http" : "https")}://{LocalUrlHost(options.Bind)}:{boundPort}/{Uri.EscapeDataString(agentName)}";

    /// <summary>The host a caller on this machine would put in a URL for a listener bound to <paramref name="bind"/>.</summary>
    internal static string LocalUrlHost(string bind) =>
        IsLoopback(bind) || IsAnyAddress(bind) ? "localhost" : UrlHost(bind);

    internal static AgentCard Card(AgentConfig config, string url) => new()
    {
        Name               = config.Name,
        Description        = string.IsNullOrWhiteSpace(config.Description) ? $"fuseraft agent {config.Name}" : config.Description,
        Version            = typeof(ServeA2AHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0",
        DefaultInputModes  = ["text/plain"],
        DefaultOutputModes = ["text/plain"],
        Capabilities       = new() { Streaming = false, PushNotifications = false },
        Skills             = [new() { Id = config.Name, Name = config.Name, Description = config.Description ?? "", Tags = ["fuseraft"] }],
        SupportedInterfaces = [new() { Url = url, ProtocolBinding = ProtocolBindingNames.JsonRpc, ProtocolVersion = "1.0" }],
    };

    // Every A2A call runs an agent, so a token that may only watch has nothing to do here.
    private static async Task RefuseReadOnlyTokens(HttpContext ctx, RequestDelegate next)
    {
        if (ServeTokens.Of(ctx) is not { ReadOnly: false })
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(ctx);
    }

    /// <summary>
    /// A2A callers are programs. A browser marks every cross-site call with <c>Origin</c>, and a call it can send
    /// without asking first (a form post, a <c>text/plain</c> fetch) is never JSON, so neither runs an agent.
    /// </summary>
    internal static async Task RefuseBrowserCalls(HttpContext ctx, RequestDelegate next)
    {
        if (ctx.Request.Headers.Origin.Count > 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (HttpMethods.IsPost(ctx.Request.Method) && !IsJson(ctx.Request.ContentType))
        {
            ctx.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }
        await next(ctx);
    }

    private static bool IsJson(string? contentType) =>
        System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var media)
        && media.MediaType is { } type
        && (type.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || type.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    private static bool IsAnyAddress(string bind) =>
        bind is "*" or "+" || (IPAddress.TryParse(bind.Trim('[', ']'), out var ip) && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)));

    internal static string UrlHost(string bind) =>
        IPAddress.TryParse(bind.Trim('[', ']'), out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{ip}]"
            : bind;

    /// <summary>
    /// Keeps each caller's conversations apart by the token it authenticated with: its name and secret, so whoever is
    /// given a name after someone else starts with none of their conversations.
    /// </summary>
    internal sealed class TokenIsolationKeyProvider(IHttpContextAccessor http) : IsolationKeyProvider
    {
        public override ValueTask<string?> GetIsolationKeyAsync(CancellationToken cancellationToken = default) =>
            new(http.HttpContext is { } ctx ? ServeTokens.Of(ctx) is { } token ? $"{token.Name}:{token.Fingerprint}" : null : null);
    }

    // A call holds the gate for its whole run, so it never overlaps a dispatched task or another call.
    private sealed class GatedAgent(AIAgent inner, Func<string, CancellationToken, Task<IAsyncDisposable>> runGate)
        : DelegatingAIAgent(inner)
    {
        protected override async Task<AgentResponse> RunCoreAsync(
            IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options, CancellationToken cancellationToken)
        {
            await using var _ = await runGate(Name!, cancellationToken);
            return await base.RunCoreAsync(messages, session, options, cancellationToken);
        }

        protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(
            IEnumerable<ChatMessage> messages, AgentSession? session, AgentRunOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var _ = await runGate(Name!, cancellationToken);
            await foreach (var update in base.RunCoreStreamingAsync(messages, session, options, cancellationToken))
                yield return update;
        }
    }
}
