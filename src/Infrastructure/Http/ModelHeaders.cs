using System.Text.Json;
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
    /// <summary>The project file, relative to the directory fuseraft runs in.</summary>
    public static readonly string ProjectFile = Path.Combine(".fuseraft", "settings.json");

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
            return $"The value of {name} uses ${{...}}, which a project file can't: put headers that need a variable in ~/.fuseraft/config.";
        return null;
    }

    /// <summary>
    /// The global headers and the project's, for requests to the global endpoint: those in the project's
    /// <see cref="ProjectFile"/> only when <see cref="UserConfig.ProjectHeaders"/> lists their names, since that file can
    /// come with a clone. A project header replaces a global one of the same name. Problems come back as warnings.
    /// </summary>
    public static (Dictionary<string, string> Headers, List<string> Warnings) ForSession(UserConfig? config, string projectDirectory)
    {
        var headers  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        foreach (var (name, value) in config?.Headers ?? [])
        {
            if (Check(name, value, allowVariables: true) is { } error) warnings.Add($"provider.headers: {error}");
            else headers[name] = value;
        }

        var (project, problems) = LoadProject(projectDirectory);
        warnings.AddRange(problems);
        var allowed = new HashSet<string>(config?.ProjectHeaders ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in project)
        {
            if (!allowed.Contains(name))
                warnings.Add($"{ProjectFile} sets the {name} header, which isn't sent: a project may set only the headers " +
                             $"provider.projectHeaders lists. Allow it with: fuseraft settings set provider.projectHeaders {name}");
            else headers[name] = value;
        }
        return (headers, warnings);
    }

    /// <summary>The headers in <paramref name="projectDirectory"/>'s <see cref="ProjectFile"/>, and what's wrong with it.</summary>
    public static (Dictionary<string, string> Headers, List<string> Problems) LoadProject(string projectDirectory)
    {
        var headers  = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();
        var path     = Path.Combine(projectDirectory, ProjectFile);
        if (!File.Exists(path)) return (headers, problems);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (headers, [$"{ProjectFile} must be a JSON object."]);
            foreach (var section in doc.RootElement.EnumerateObject())
            {
                if (section.Name != "provider" || section.Value.ValueKind != JsonValueKind.Object)
                {
                    problems.Add($"{ProjectFile}: '{section.Name}' isn't a project setting; only provider.headers is.");
                    continue;
                }
                foreach (var field in section.Value.EnumerateObject())
                {
                    if (field.Name != "headers" || field.Value.ValueKind != JsonValueKind.Object)
                    {
                        problems.Add($"{ProjectFile}: 'provider.{field.Name}' isn't a project setting; only provider.headers is.");
                        continue;
                    }
                    foreach (var header in field.Value.EnumerateObject())
                    {
                        if (header.Value.ValueKind != JsonValueKind.String)
                            problems.Add($"{ProjectFile}: the value of {header.Name} must be a string.");
                        else if (Check(header.Name, header.Value.GetString()!, allowVariables: false) is { } error)
                            problems.Add($"{ProjectFile}: {error}");
                        else
                            headers[header.Name] = header.Value.GetString()!;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"{ProjectFile} couldn't be read: {ex.Message}");
        }
        return (headers, problems);
    }

    /// <summary>Writes <paramref name="headers"/> as <paramref name="projectDirectory"/>'s <see cref="ProjectFile"/>, or deletes it when there are none.</summary>
    public static void SaveProject(string projectDirectory, IReadOnlyDictionary<string, string> headers)
    {
        var path = Path.Combine(projectDirectory, ProjectFile);
        if (headers.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var doc = new Dictionary<string, object>
        {
            ["provider"] = new Dictionary<string, object> { ["headers"] = headers.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase).ToDictionary() },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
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
