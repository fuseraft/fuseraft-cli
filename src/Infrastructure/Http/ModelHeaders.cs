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
    /// The global headers and the project's, for requests to the global endpoint. The project's are used only once you
    /// approve its <see cref="ProjectFile"/> as it is now (see <see cref="ProjectApprovals"/>), since that file can come
    /// with a clone; a project header replaces a global one of the same name. <c>Pending</c> is the project's headers
    /// when they're waiting for approval, for a caller that can ask; problems come back as warnings.
    /// </summary>
    public static SessionHeaders ForSession(UserConfig? config, string projectDirectory)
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
        if (project.Count == 0) return new(headers, warnings, null);
        if (ProjectApprovals.IsApproved(project))
        {
            foreach (var (name, value) in project) headers[name] = value;
            return new(headers, warnings, null);
        }
        warnings.Add(PendingWarning(project, ProjectApprovals.WasApproved(projectDirectory)));
        return new(headers, warnings, project);
    }

    /// <summary>What to tell someone whose project headers aren't used yet.</summary>
    public static string PendingWarning(IReadOnlyDictionary<string, string> project, bool changed)
    {
        var names = string.Join(", ", project.Keys.Order(StringComparer.OrdinalIgnoreCase));
        return changed
            ? $"{ProjectFile} changed since you approved it, so its headers ({names}) aren't sent until you approve it again: run fuseraft settings trust here."
            : $"{ProjectFile} sets headers ({names}) that aren't sent until you approve the file: run fuseraft settings trust here.";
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

/// <summary>The headers a session sends to the global endpoint, what's wrong, and the project's headers awaiting approval.</summary>
public sealed record SessionHeaders(
    Dictionary<string, string> Headers, List<string> Warnings, IReadOnlyDictionary<string, string>? Pending);

/// <summary>
/// The project settings files you approved, in <c>~/.fuseraft/trusted-settings.json</c>, by what they set: a file is used
/// when its settings are exactly ones you approved, wherever it is (another clone, a bot's worktree), and stops being
/// used when it changes, until you approve it again. The same rule as enabling a bot.
/// </summary>
public static class ProjectApprovals
{
    private sealed record Approval(string Path, string Fingerprint, DateTimeOffset At);

    public static string FilePath => Path.Combine(fuseraft.Core.FuseraftPaths.GlobalRoot, "trusted-settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>A short hash of exactly what <paramref name="headers"/> set: names case-insensitively, values as written.</summary>
    public static string Fingerprint(IReadOnlyDictionary<string, string> headers)
    {
        var text = string.Concat(headers.OrderBy(h => h.Key.ToLowerInvariant(), StringComparer.Ordinal)
            .Select(h => $"header\n{h.Key.ToLowerInvariant()}\n{h.Value}\n"));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
    }

    public static bool IsApproved(IReadOnlyDictionary<string, string> headers)
    {
        var fingerprint = Fingerprint(headers);
        return Load().Any(a => a.Fingerprint == fingerprint);
    }

    /// <summary>Whether some version of <paramref name="projectDirectory"/>'s file was approved there.</summary>
    public static bool WasApproved(string projectDirectory) => Load().Any(a => a.Path == Full(projectDirectory));

    /// <summary>Approves <paramref name="headers"/>, as <paramref name="projectDirectory"/>'s file sets them now, replacing its earlier approval.</summary>
    public static void Approve(string projectDirectory, IReadOnlyDictionary<string, string> headers)
    {
        var path = Full(projectDirectory);
        Save([.. Load().Where(a => a.Path != path), new Approval(path, Fingerprint(headers), DateTimeOffset.UtcNow)]);
    }

    /// <summary>Withdraws <paramref name="projectDirectory"/>'s approval; false when it had none.</summary>
    public static bool Revoke(string projectDirectory)
    {
        var path = Full(projectDirectory);
        var all  = Load();
        if (all.All(a => a.Path != path)) return false;
        Save([.. all.Where(a => a.Path != path)]);
        return true;
    }

    private static string Full(string dir) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(dir));

    private static List<Approval> Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Approval>>(File.ReadAllText(FilePath), Json) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void Save(List<Approval> approvals)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(approvals, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, FilePath, overwrite: true);
    }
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
