using fuseraft.Core.Models.Config;

namespace fuseraft.Infrastructure;

/// <summary>Timeouts, retry budget and Ollama context window for model calls from the global config's <c>provider</c> section, clamped so a hand-edited file can't wedge every call.</summary>
public sealed record TransportOptions
{
    public const int DefaultRequestTimeoutSeconds    = 20 * 60;
    public const int DefaultStreamIdleTimeoutSeconds = 5 * 60;
    public const int DefaultMaxRetries               = 3;

    public const int MinRequestTimeoutSeconds    = 30;
    public const int MaxRequestTimeoutSeconds    = 2 * 60 * 60;
    public const int MinStreamIdleTimeoutSeconds = 30;
    public const int MaxStreamIdleTimeoutSeconds = 60 * 60;
    public const int MaxRetriesLimit               = 10;
    public const int MinOllamaContextLength        = 2_048;
    public const int MaxOllamaContextLength        = 1_048_576;

    // Dead-socket floor: with no bytes at all (not even keep-alive pings) for this long the connection is gone.
    private static readonly TimeSpan MinByteIdleTimeout = TimeSpan.FromSeconds(120);

    public static TransportOptions Default { get; } = new();

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(DefaultRequestTimeoutSeconds);

    public TimeSpan StreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(DefaultStreamIdleTimeoutSeconds);

    public int MaxRetries { get; init; } = DefaultMaxRetries;

    /// <summary>The <c>num_ctx</c> asked of an Ollama server; null lets <c>OllamaServer</c> pick it from the model.</summary>
    public int? OllamaContextLength { get; init; }

    /// <summary>Headers from the global config and the project, sent with requests to <see cref="HeadersOrigin"/> only.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>The origin of the global config's endpoint, which <see cref="Headers"/> were set for.</summary>
    public string HeadersOrigin { get; init; } = string.Empty;

    /// <summary>
    /// These options with the global config's and <paramref name="projectDirectory"/>'s headers (see
    /// <see cref="ModelHeaders.ForSession"/>); <paramref name="warnings"/> says what was left out and why.
    /// </summary>
    public TransportOptions WithSessionHeaders(UserConfig? cfg, string projectDirectory, out List<string> warnings)
    {
        (var headers, warnings) = ModelHeaders.ForSession(cfg, projectDirectory);
        var origin = cfg is null ? string.Empty
            : KeyStore.ProviderKeys.Origin(ChatClientFactory.EndpointFor(cfg.ModelId, cfg.Provider, cfg.Endpoint));
        return this with { Headers = headers, HeadersOrigin = origin };
    }

    /// <summary>Never shorter than <see cref="StreamIdleTimeout"/>, or the byte-level check would fire first and make a raised idle window meaningless.</summary>
    public TimeSpan ByteIdleTimeout => StreamIdleTimeout > MinByteIdleTimeout ? StreamIdleTimeout : MinByteIdleTimeout;

    public static TransportOptions From(UserConfig? cfg) => new()
    {
        RequestTimeout = cfg?.RequestTimeoutSeconds is { } r
            ? TimeSpan.FromSeconds(Math.Clamp(r, MinRequestTimeoutSeconds, MaxRequestTimeoutSeconds))
            : TimeSpan.FromSeconds(DefaultRequestTimeoutSeconds),
        StreamIdleTimeout = cfg?.StreamIdleTimeoutSeconds is { } s
            ? TimeSpan.FromSeconds(Math.Clamp(s, MinStreamIdleTimeoutSeconds, MaxStreamIdleTimeoutSeconds))
            : TimeSpan.FromSeconds(DefaultStreamIdleTimeoutSeconds),
        MaxRetries = cfg?.MaxRetries is { } m ? Math.Clamp(m, 0, MaxRetriesLimit) : DefaultMaxRetries,
        OllamaContextLength = cfg?.OllamaContextLength is { } n
            ? Math.Clamp(n, MinOllamaContextLength, MaxOllamaContextLength)
            : null,
    };
}
