using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using fuseraft.Core;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// What fuseraft asks an Ollama server: whether a local endpoint is one, and the context window (<c>num_ctx</c>) to
/// request for a model. Ollama otherwise runs every model at its server default of a few thousand tokens and drops
/// the start of a longer prompt without an error, so the system prompt and the user's request are the first to go.
/// </summary>
internal static class OllamaServer
{
    /// <summary>The most fuseraft asks for when the model sets no <c>num_ctx</c> and none is configured: room for the system prompt, tool schemas and a few file reads without the memory a model's full trained window would take.</summary>
    internal const int DefaultMaxContextLength = 32_768;

    internal static readonly TimeSpan Timeout = ModelLimitsClient.Timeout;

    private static readonly HttpClient Http = UserAgentHandler.Client(Timeout);

    // Only answers a server gave are kept, so a server that wasn't running yet is asked again next time.
    private static readonly ConcurrentDictionary<string, bool> IsOllamaByRoot = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, int> ContextByModel = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The server root of an Ollama endpoint, without a trailing <c>/</c> or the OpenAI-compatible <c>/v1</c>.</summary>
    internal static string RootOf(string endpoint)
    {
        var root = endpoint.Trim().TrimEnd('/');
        return root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? root[..^3] : root;
    }

    /// <summary>
    /// Whether an OpenAI-compatible endpoint is Ollama's <c>/v1</c>, which ignores <c>num_ctx</c>, so its chats should
    /// go through the native API: only a local server with no API key, at <c>/v1</c> or its root, is asked.
    /// </summary>
    internal static bool MayBeOllama(string? endpoint, string? apiKey)
    {
        if (!string.IsNullOrEmpty(apiKey) || !LocalEndpoint.IsLocal(endpoint)) return false;
        var raw = endpoint!.Trim();
        if (!raw.Contains("://")) raw = "http://" + raw;
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri)
               && uri.AbsolutePath.TrimEnd('/') is "" or "/v1";
    }

    /// <summary>Whether the server at <paramref name="root"/> answers Ollama's <c>GET /api/version</c>.</summary>
    internal static async Task<bool> IsOllamaAsync(HttpMessageInvoker? http, string root, CancellationToken ct)
    {
        if (IsOllamaByRoot.TryGetValue(root, out var known)) return known;
        try
        {
            using var doc = await SendAsync(http ?? Http, HttpMethod.Get, $"{root}/api/version", null, ct);
            var isOllama = doc?.RootElement is { ValueKind: JsonValueKind.Object } r
                           && r.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String;
            IsOllamaByRoot[root] = isOllama;
            return isOllama;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The <c>num_ctx</c> to request for <paramref name="model"/>: <paramref name="configured"/> when set; else the
    /// model's own <c>num_ctx</c> parameter; else its trained window capped at <see cref="DefaultMaxContextLength"/>.
    /// Null when the server can't be asked or doesn't say, which leaves Ollama's own default in place.
    /// </summary>
    internal static async Task<int?> ContextLengthAsync(
        HttpMessageInvoker? http, string root, string model, int? configured, CancellationToken ct)
    {
        if (configured is > 0) return configured;
        var key = $"{root}|{model}";
        if (ContextByModel.TryGetValue(key, out var known)) return known;
        try
        {
            var body = JsonSerializer.Serialize(new { model });
            using var doc = await SendAsync(http ?? Http, HttpMethod.Post, $"{root}/api/show", body, ct);
            if (doc is null || FromShow(doc.RootElement) is not { } length) return null;
            ContextByModel[key] = length;
            return length;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The window to request from one <c>/api/show</c> answer: its <c>num_ctx</c> parameter, else its <c>*.context_length</c> capped.</summary>
    internal static int? FromShow(JsonElement show)
    {
        if (show.ValueKind != JsonValueKind.Object) return null;

        if (show.TryGetProperty("parameters", out var p) && p.ValueKind == JsonValueKind.String)
            foreach (var line in p.GetString()!.Split('\n'))
            {
                var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && parts[0] == "num_ctx"
                    && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
                    return n;
            }

        if (show.TryGetProperty("model_info", out var info) && info.ValueKind == JsonValueKind.Object)
            foreach (var prop in info.EnumerateObject())
                if (prop.Name.EndsWith(".context_length", StringComparison.Ordinal)
                    && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var trained) && trained > 0)
                    return (int)Math.Min(trained, DefaultMaxContextLength);

        return null;
    }

    internal static void ClearCaches()
    {
        IsOllamaByRoot.Clear();
        ContextByModel.Clear();
    }

    private static async Task<JsonDocument?> SendAsync(
        HttpMessageInvoker http, HttpMethod method, string url, string? json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var response = await http.SendAsync(request, timeout.Token);
        if (!response.IsSuccessStatusCode) return null;
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
    }
}
