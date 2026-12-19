using System.Text.RegularExpressions;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.KeyStore;

namespace fuseraft.Infrastructure;

/// <summary>
/// Extra HTTP headers on model requests, such as a gateway's <c>x-litellm-tags</c>: from the global config's
/// <c>provider.headers</c>, a project's <c>.fuseraft/settings.json</c>, and a team file's <c>models.&lt;name&gt;.headers</c>.
/// Each is sent only to the endpoint it was set for.
/// </summary>
public static partial class ModelHeaders
{
    // Credentials, what the HTTP stack owns, and the headers fuseraft sets itself.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "proxy-authorization", "x-api-key", "api-key", "cookie",
        "host", "content-length", "content-type", "content-encoding", "transfer-encoding", "connection", "te", "upgrade",
        SessionAffinityHandler.LiteLlmHeader, SessionAffinityHandler.XaiHeader,
    };

    /// <summary>Why <paramref name="name"/>: <paramref name="value"/> can't be sent, or null when it can.</summary>
    public static string? Check(string name, string value, bool allowVariables)
    {
        if (!TokenPattern().IsMatch(name))
            return $"'{name}' isn't a valid header name.";
        if (Reserved.Contains(name))
            return $"The {name} header can't be set: fuseraft sets it, or it carries credentials.";
        if (value.Any(c => c is '\r' or '\n' or '\0'))
            return $"The value of {name} has a line break in it.";
        if (value.Length > 8192)
            return $"The value of {name} is longer than 8192 characters.";
        if (!allowVariables && value.Contains("${"))
            return $"The value of {name} uses ${{...}}, which a project file can't: put headers that need a variable in ~/.fuseraft/settings.json.";
        return null;
    }

    /// <summary>
    /// The global headers and the project's, for requests to the global endpoint: a project header (used only once its
    /// file is approved, see <see cref="ProjectSettings"/>) replaces a global one of the same name.
    /// </summary>
    public static SessionHeaders ForSession(UserConfig? config, ProjectSession project)
    {
        var headers  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        foreach (var (name, value) in config?.Headers ?? [])
        {
            if (Check(name, value, allowVariables: true) is { } error) warnings.Add($"provider.headers: {error}");
            else headers[name] = value;
        }
        foreach (var (name, value) in project.Headers) headers[name] = value;
        return new(headers, warnings);
    }

    /// <summary>
    /// <paramref name="headers"/> with each <c>${VAR}</c> replaced by its value; throws naming the header when a
    /// variable isn't set, rather than send it empty.
    /// </summary>
    public static Dictionary<string, string> Expand(IReadOnlyDictionary<string, string> headers, string modelId)
    {
        var expanded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            expanded[name] = VariablePattern().Replace(value, m =>
                Environment.GetEnvironmentVariable(m.Groups[1].Value) is { } set
                    ? set
                    : throw new InvalidOperationException(
                        $"The {name} header for model '{modelId}' needs the environment variable {m.Groups[1].Value}, which isn't set."));
            if (Check(name, expanded[name], allowVariables: true) is { } error)
                throw new InvalidOperationException($"Model '{modelId}': {error}");
        }
        return expanded;
    }

    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex VariablePattern();
}

/// <summary>The headers a session sends to the global endpoint, and what's wrong with the global ones.</summary>
public sealed record SessionHeaders(Dictionary<string, string> Headers, List<string> Warnings);

/// <summary>Adds a model's headers to its requests, only to its own endpoint's origin, replacing any of the same name.</summary>
internal sealed class ModelHeadersHandler(string origin, IReadOnlyDictionary<string, string> headers) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri && ProviderKeys.Origin(uri.GetLeftPart(UriPartial.Authority)) == origin)
            foreach (var (name, value) in headers)
            {
                request.Headers.Remove(name);
                request.Headers.TryAddWithoutValidation(name, value);
            }
        return base.SendAsync(request, cancellationToken);
    }
}
