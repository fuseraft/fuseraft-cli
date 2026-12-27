using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.KeyStore;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Serve;

/// <summary>Where one key may go: requests under <see cref="Address"/>, in one of <see cref="Headers"/>.</summary>
/// <param name="Models">For a model's key, the models it may call there; only the model API's own paths are allowed then.</param>
/// <param name="WholeOrigin">Any path on the server, for an MCP server that names its own message address.</param>
internal sealed record ServeA2AKeyRule(
    string Variable, Uri Address, IReadOnlyCollection<string> Headers, IReadOnlyCollection<string>? Models = null, bool WholeOrigin = false)
{
    private static readonly string[] ModelCalls = ["/chat/completions", "/responses", "/messages", "/messages/count_tokens", "/api/chat", "/api/show"];

    public bool Allows(string variable, string header, Uri target, HttpMethod method, string? model)
    {
        if (variable != Variable || !Headers.Contains(header, StringComparer.OrdinalIgnoreCase) || ProviderKeys.Origin(target.AbsoluteUri) != ProviderKeys.Origin(Address.AbsoluteUri))
            return false;
        var path = target.AbsolutePath;
        if (Models is null)
            return WholeOrigin || path == Address.AbsolutePath || path.StartsWith(Address.AbsolutePath.TrimEnd('/') + "/", StringComparison.Ordinal);
        if (method == HttpMethod.Get) return path.EndsWith("/models", StringComparison.Ordinal);
        return method == HttpMethod.Post && ModelCalls.Any(c => path.EndsWith(c, StringComparison.Ordinal))
            && model is not null && Models.Contains(model, StringComparer.Ordinal);
    }
}

/// <summary>
/// The keys a team uses and where each may go, so a contained A2A caller can be given placeholders instead
/// (<see cref="ServeA2AKeyGateway"/>). A team with a key that can't be kept out of the container is refused.
/// </summary>
internal sealed partial class ServeA2AKeys
{
    private static readonly string[] ModelHeaders = ["Authorization", "x-api-key", "api-key"];

    private ServeA2AKeys(IReadOnlyList<ServeA2AKeyRule> rules, IReadOnlyList<string> plain)
    {
        Rules = rules;
        Plain = plain;
        Variables = [.. rules.Select(r => r.Variable).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<ServeA2AKeyRule> Rules { get; }

    /// <summary>The variables that hold keys; each is set on this machine.</summary>
    public IReadOnlyList<string> Variables { get; }

    /// <summary>Variables that only name a host, which the container gets as they are.</summary>
    public IReadOnlyList<string> Plain { get; }

    /// <summary>Throws <see cref="InvalidOperationException"/> when a key would have to enter the container.</summary>
    public static ServeA2AKeys From(OrchestrationConfig config)
    {
        RefuseLiteralKeys(JsonSerializer.SerializeToNode(config), holdsSecrets: false);

        var rules = new List<ServeA2AKeyRule>();
        var plain = new SortedSet<string>(StringComparer.Ordinal);

        using (var resolver = new ChatClientFactory(config.Models.Count > 0 ? config.Models : null))
        {
            var models = config.Agents.Where(a => a.RemoteAgent is null && a.AcpAgent is null && a.Check is null)
                .SelectMany(a => a.SubagentModel is { Length: > 0 } sub ? new[] { a.Model, new ModelConfig { ModelId = sub } } : [a.Model])
                .Concat(config.Models.Keys.Select(k => new ModelConfig { ModelId = k }))
                .Concat(config.Compaction?.Model is { } summarizer ? [summarizer] : [])
                .Select(resolver.Resolve)
                .SelectMany(m => (m.FalloverModels ?? []).Select(resolver.Resolve).Prepend(m))
                .ToList();
            foreach (var group in models.GroupBy(m => ChatClientFactory.EndpointFor(m.ModelId, m.Provider, m.Endpoint)))
                foreach (var variable in group.SelectMany(m => (m.ApiKeyEnvVars ?? []).Append(m.ApiKeyEnvVar)).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct())
                    rules.Add(new ServeA2AKeyRule(variable.Trim(), new Uri(group.Key), ModelHeaders, [.. group.Select(m => m.ModelId).Distinct()]));
            foreach (var model in models)
                foreach (var (header, value) in model.Headers ?? [])
                    foreach (var variable in Tokens(value))
                        rules.Add(new ServeA2AKeyRule(variable, new Uri(ChatClientFactory.EndpointFor(model.ModelId, model.Provider, model.Endpoint)), [header], [model.ModelId]));
        }

        foreach (var server in config.McpServers)
        {
            var what = $"MCP server '{server.Name}'";
            if (server.OAuth is not null)
                throw new InvalidOperationException($"--a2a-isolate can't serve {what}: its sign-in would have to be kept in each caller's container. Serve a team file without it.");
            if (!server.Transport.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                if (server.Env.Values.SelectMany(v => Tokens(v)).FirstOrDefault() is { } variable)
                    throw new InvalidOperationException(
                        $"--a2a-isolate can't serve {what}: it runs inside each caller's container, where the caller's agents could read {variable}. " +
                        "Run it elsewhere as an http server, or serve a team file without it.");
                continue;
            }
            var whole = server.TransportMode.Trim().Equals("sse", StringComparison.OrdinalIgnoreCase);
            AddHeaders(what, server.Url ?? string.Empty, server.Headers, whole);
        }
        foreach (var (name, profile) in config.ApiProfiles) AddHeaders($"API profile '{name}'", profile.BaseUrl, profile.DefaultHeaders);
        foreach (var agent in config.Agents)
            if (agent.RemoteAgent is { } remote) AddHeaders($"remote agent '{agent.Name}'", remote.Url, remote.Headers);
        if (config.Memory?.Webhook is { } memory)
            foreach (var url in new[] { memory.LoadUrl, memory.SaveUrl }.OfType<string>()) AddHeaders("the memory webhook", url, memory.Headers);
        foreach (var host in config.Security.HttpAllowedHosts) plain.UnionWith(Tokens(host));

        rules.RemoveAll(r => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(r.Variable)));
        plain.RemoveWhere(n => Reserved.Contains(n) || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(n)));
        if (rules.FirstOrDefault(r => plain.Contains(r.Variable)) is { } both)
            throw new InvalidOperationException($"--a2a-isolate can't keep {both.Variable} out of callers' containers: the team uses it both as a key and in an address.");
        return new ServeA2AKeys(rules, [.. plain]);

        void AddHeaders(string what, string url, IReadOnlyDictionary<string, string> headers, bool wholeOrigin = false)
        {
            var authority = Authority().Match(url);
            if (Tokens(url).Except(Tokens(authority.Value)).FirstOrDefault() is { } inUrl || (inUrl = authority.Value.Contains('@') ? "a credential" : null) is not null)
                throw new InvalidOperationException($"--a2a-isolate can't serve {what}: its address holds {inUrl}, which the caller's agents could read. Send keys in headers.");
            plain.UnionWith(Tokens(url));
            foreach (var (header, value) in headers)
                foreach (var variable in Tokens(value))
                    if (Uri.TryCreate(ProcessHelper.ExpandEnvTokens(url), UriKind.Absolute, out var address))
                        rules.Add(new ServeA2AKeyRule(variable, address, [header], WholeOrigin: wholeOrigin));
        }
    }

    // The container has its own of these, and the daemon's own tokens are never a caller's.
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "HOME", "PATH", "PWD", FuseraftPaths.HomeOverrideEnvVar, ServeA2AHost.TokenVariable, ServeHttpHost.TokenVariable, ServeTls.PasswordVariable,
    };

    // The container gets a copy of the team file, so a key written in it would go along.
    private static void RefuseLiteralKeys(JsonNode? node, bool holdsSecrets)
    {
        switch (node)
        {
            case JsonArray items:
                foreach (var item in items) RefuseLiteralKeys(item, holdsSecrets);
                break;
            case JsonObject fields:
                foreach (var (name, value) in fields)
                {
                    var isKey = name.ToLowerInvariant() is "apikey" or "apikeys" or "clientsecret" || holdsSecrets && SecretName().IsMatch(name);
                    var texts = value is JsonArray list ? list.AsEnumerable() : [value];
                    if (isKey && texts.OfType<JsonValue>().Any(v => v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && !Tokens(text).Any()))
                        throw new InvalidOperationException(
                            $"--a2a-isolate gives callers' containers a copy of the team file, and it has a key written in it ('{name}'). " +
                            "Put the key in an environment variable and name that instead.");
                    RefuseLiteralKeys(value, name.ToLowerInvariant() is "headers" or "defaultheaders" or "env");
                }
                break;
        }
    }

    private static IEnumerable<string> Tokens(string? text) =>
        string.IsNullOrEmpty(text) ? [] : EnvToken().Matches(text).Select(m => m.Groups[1].Value);

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex EnvToken();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.-]*://[^/?#]*")]
    private static partial Regex Authority();

    [GeneratedRegex("auth|token|secret|key|password|credential|cookie", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();
}
