using System.ComponentModel;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using fuseraft.Core.Models.Config;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>A search backend the <c>web_search</c> tool can use, and how to reach it.</summary>
public sealed record WebSearchBackend(string Provider, string? ApiKey, string? Url)
{
    /// <summary>
    /// The backend <paramref name="config"/> asks for, or null when none is usable. <paramref name="env"/> reads an
    /// environment variable (a parameter so tests needn't touch the process's).
    /// </summary>
    public static WebSearchBackend? Resolve(WebSearchConfig? config, Func<string, string?> env, string? chatProvider = null)
    {
        var anthropicChat = string.Equals(chatProvider?.Trim(), "anthropic", StringComparison.OrdinalIgnoreCase);
        var provider = config?.Provider?.Trim().ToLowerInvariant() ?? WebSearchConfig.Auto;
        var brave    = env("BRAVE_API_KEY") is { Length: > 0 } b ? b : null;
        var tavily   = env("TAVILY_API_KEY") is { Length: > 0 } t ? t : null;
        var url      = config?.Url is { Length: > 0 } u ? u.TrimEnd('/') : null;
        return provider switch
        {
            WebSearchConfig.Brave   => brave  is null ? null : new(WebSearchConfig.Brave, brave, null),
            WebSearchConfig.Tavily  => tavily is null ? null : new(WebSearchConfig.Tavily, tavily, null),
            WebSearchConfig.SearXng => url    is null ? null : new(WebSearchConfig.SearXng, null, url),
            WebSearchConfig.Anthropic => anthropicChat ? new(WebSearchConfig.Anthropic, null, null) : null,
            WebSearchConfig.Auto    => brave  is not null ? new(WebSearchConfig.Brave, brave, null)
                                     : tavily is not null ? new(WebSearchConfig.Tavily, tavily, null)
                                     : url    is not null ? new(WebSearchConfig.SearXng, null, url)
                                     : anthropicChat      ? new(WebSearchConfig.Anthropic, null, null)
                                     : null,
            _ => null,
        };
    }

    /// <summary>Why <see cref="Resolve"/> found nothing, for <c>/tools</c> and the docs' troubleshooting.</summary>
    public static string Missing(WebSearchConfig? config) => (config?.Provider?.Trim().ToLowerInvariant() ?? WebSearchConfig.Auto) switch
    {
        WebSearchConfig.Off     => "webSearch.provider is off.",
        WebSearchConfig.Brave   => "webSearch.provider is brave, but BRAVE_API_KEY isn't set.",
        WebSearchConfig.Tavily  => "webSearch.provider is tavily, but TAVILY_API_KEY isn't set.",
        WebSearchConfig.SearXng => "webSearch.provider is searxng, but webSearch.url isn't set.",
        WebSearchConfig.Anthropic => "webSearch.provider is anthropic, which needs an Anthropic model.",
        _                       => "Set BRAVE_API_KEY or TAVILY_API_KEY, or webSearch.url for a SearXNG server, or chat with an Anthropic model.",
    };
}

/// <summary>
/// Stands in the tool list for Anthropic's own web search, so <c>/tools</c> and safe mode treat it like any tool; the
/// request swaps it for <see cref="HostedWebSearchTool"/>, which Anthropic runs on its side.
/// </summary>
public sealed class HostedWebSearchFunction : AIFunction
{
    public override string Name => "web_search";

    public override string Description => "Search the web (run by the model's provider).";

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
        ValueTask.FromResult<object?>("[ERROR] web_search runs on the provider's side and can't be called here.");

    /// <summary>Whether <paramref name="tool"/> is the marker, however many wrappers the REPL put around it.</summary>
    public static bool Is(AITool tool) => tool.GetService(typeof(HostedWebSearchFunction)) is not null;

    /// <summary>Whether a chat on <paramref name="provider"/> can use it: only Anthropic's API runs this search.</summary>
    public static bool Supports(string? provider) =>
        string.Equals(provider?.Trim(), "anthropic", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One search hit.</summary>
public sealed record WebSearchHit(string Title, string Url, string Snippet);

/// <summary>
/// <c>web_search</c>: finds pages on the web through the configured backend. Read-only; the results carry URLs the
/// model can open with <c>http_get</c>.
/// </summary>
public sealed class WebSearchPlugin(WebSearchBackend backend, HttpClient? http = null)
{
    public const int MaxResultsCap = 20;

    private static readonly HttpClient DefaultHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HttpClient _http = http ?? DefaultHttp;

    [Description("Search the web. Returns titles, URLs and snippets; open a result with http_get when it's on. Use for current facts, docs and error messages you can't answer from the code.")]
    public async Task<string> WebSearchAsync(
        [Description("What to search for, as you'd type it into a search engine.")]
        string query,
        [Description("How many results, 1-20. Default 8.")]
        int maxResults = 8,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return "[ERROR] query must not be empty.";
        var count = Math.Clamp(maxResults, 1, MaxResultsCap);
        try
        {
            var hits = backend.Provider switch
            {
                WebSearchConfig.Brave   => await BraveAsync(query, count, cancellationToken),
                WebSearchConfig.Tavily  => await TavilyAsync(query, count, cancellationToken),
                _                       => await SearXngAsync(query, count, cancellationToken),
            };
            return Format(query, backend.Provider, hits.Take(count).ToList());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return $"[ERROR] {backend.Provider} search failed: {EnvSecretMasker.Mask(ex.Message)}";
        }
    }

    internal static string Format(string query, string provider, IReadOnlyList<WebSearchHit> hits)
    {
        if (hits.Count == 0) return $"No results for \"{query}\" ({provider}).";
        var sb = new StringBuilder($"Results for \"{query}\" ({provider}):\n");
        for (var i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            sb.Append('\n').Append(i + 1).Append(". ").Append(Clean(h.Title, 200)).Append('\n')
              .Append("   ").Append(h.Url).Append('\n');
            if (Clean(h.Snippet, 400) is { Length: > 0 } snippet) sb.Append("   ").Append(snippet).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static readonly System.Text.RegularExpressions.Regex Tags = new("<[^>]+>", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var plain = System.Net.WebUtility.HtmlDecode(Tags.Replace(text, "")).Replace('\n', ' ').Trim();
        while (plain.Contains("  ")) plain = plain.Replace("  ", " ");
        return plain.Length > max ? plain[..max] + "…" : plain;
    }

    private async Task<List<WebSearchHit>> BraveAsync(string query, int count, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(query)}&count={count}");
        req.Headers.Add("Accept", "application/json");
        req.Headers.Add("X-Subscription-Token", backend.ApiKey);
        using var doc = await SendAsync(req, ct);
        return [.. Items(doc.RootElement, "web", "results").Select(r =>
            new WebSearchHit(Str(r, "title"), Str(r, "url"), Str(r, "description")))];
    }

    private async Task<List<WebSearchHit>> TavilyAsync(string query, int count, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search")
        {
            Content = JsonContent.Create(new { query, max_results = count }),
        };
        req.Headers.Add("Authorization", $"Bearer {backend.ApiKey}");
        using var doc = await SendAsync(req, ct);
        return [.. Items(doc.RootElement, "results").Select(r =>
            new WebSearchHit(Str(r, "title"), Str(r, "url"), Str(r, "content")))];
    }

    private async Task<List<WebSearchHit>> SearXngAsync(string query, int count, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{backend.Url}/search?q={Uri.EscapeDataString(query)}&format=json");
        using var doc = await SendAsync(req, ct);
        return [.. Items(doc.RootElement, "results").Take(count).Select(r =>
            new WebSearchHit(Str(r, "title"), Str(r, "url"), Str(r, "content")))];
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}: {(body.Length > 300 ? body[..300] : body)}");
        return JsonDocument.Parse(body);
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, params string[] path)
    {
        var e = root;
        foreach (var key in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out e)) return [];
        return e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : [];
    }

    private static string Str(JsonElement e, string key) =>
        e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
