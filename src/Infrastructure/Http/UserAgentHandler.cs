using System.Reflection;

namespace fuseraft.Infrastructure;

/// <summary>Names fuseraft as the client on model requests, in place of the SDK's own User-Agent.</summary>
internal sealed class UserAgentHandler : DelegatingHandler
{
    // Kept free of OS and runtime details: gateways such as LiteLLM tag spend by the exact string,
    // so every machine running one release should report the same one.
    public static readonly string Value = "fuseraft/" + Version();

    public UserAgentHandler() { }

    public UserAgentHandler(HttpMessageHandler inner) : base(inner) { }

    /// <summary>A client whose requests carry <see cref="Value"/>.</summary>
    public static HttpClient Client(TimeSpan? timeout = null)
    {
        var client = new HttpClient(new UserAgentHandler(new SocketsHttpHandler()));
        if (timeout is { } t) client.Timeout = t;
        return client;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove("User-Agent");
        request.Headers.TryAddWithoutValidation("User-Agent", Value);
        return base.SendAsync(request, cancellationToken);
    }

    // MinVer's informational version carries the commit after a '+'; the release number is enough.
    private static string Version()
    {
        var informational = typeof(UserAgentHandler).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational)) return "unknown";
        var plus = informational.IndexOf('+');
        return plus < 0 ? informational : informational[..plus];
    }
}
