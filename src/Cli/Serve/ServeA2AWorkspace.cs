using System.Text.Json.Nodes;
using fuseraft.Cli.Team;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Cli.Serve;

/// <summary>
/// What a contained A2A caller is given of this machine: copies of the team's files and a read-only copy of the
/// project's current branch. The keys the team uses stay here (<see cref="Keys"/>).
/// </summary>
internal sealed class ServeA2AWorkspace
{
    // As they were when the daemon started: Keys was worked out from these, and a later edit could bring in a key of its own.
    private readonly IReadOnlyDictionary<string, byte[]> _files;

    private ServeA2AWorkspace(string configFile, IReadOnlyDictionary<string, byte[]> files, string repository, string subfolder, ServeA2AKeys keys, JsonObject settings)
    {
        ConfigFile  = configFile;
        _files      = files;
        Repository  = repository;
        Subfolder   = subfolder;
        Keys        = keys;
        Settings    = settings;
    }

    /// <summary>The project's git repository.</summary>
    public string Repository { get; }

    /// <summary>The daemon's working directory inside <see cref="Repository"/>; empty at its root.</summary>
    public string Subfolder { get; }

    public ServeA2AKeys Keys { get; }

    /// <summary>The global default model, without which a team file that leans on it wouldn't load.</summary>
    public JsonObject Settings { get; }

    /// <summary>The team file's path under the folder <see cref="StageAsync"/> copies it to.</summary>
    public string ConfigFile { get; }

    /// <summary>Throws <see cref="InvalidOperationException"/> when this project or team can't be run in a container.</summary>
    /// <param name="config">The compiled team, with the global defaults filled in.</param>
    public static async Task<ServeA2AWorkspace> CreateAsync(string configPath, OrchestrationConfig config, UserConfig? user, string directory)
    {
        if (config.Security.ShellContainer is not null)
            throw new InvalidOperationException(
                "--a2a-isolate already runs each caller in a container, and the team's security.shellContainer can't start another inside it. " +
                "Serve a team file without it.");
        if (config.Security.FileSystemSandboxPath is { Length: > 0 } sandbox && (Path.IsPathRooted(sandbox) || sandbox.StartsWith('~')))
            throw new InvalidOperationException(
                $"--a2a-isolate gives each caller its own checkout, where security.fileSystemSandboxPath '{sandbox}' doesn't exist. Make it relative.");
        foreach (var agent in config.Agents.Where(a => a.RemoteAgent is null && a.AcpAgent is null && a.Check is null))
        {
            var model    = config.Models.TryGetValue(agent.Model.ModelId, out var alias) ? alias : agent.Model;
            var endpoint = ChatClientFactory.EndpointFor(model.ModelId, model.Provider, model.Endpoint);
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && ServeA2AHost.IsLoopback(uri.Host))
                throw new InvalidOperationException(
                    $"{agent.Name}'s model is at {uri.GetLeftPart(UriPartial.Authority)}, which a container can't reach: localhost there is the container. " +
                    "Use a model served from another machine.");
        }

        var files = TeamConfigLoader.AgentFilePaths(configPath).Append(configPath).ToList();
        var root  = CommonFolder(files);
        if (ReferencesRootedAgentFile(configPath))
            throw new InvalidOperationException("--a2a-isolate copies the team's agent files for each caller, so the team file must name them by relative paths.");

        var top = await GitAsync(directory, "rev-parse", "--show-toplevel");
        if (top.ExitCode != 0)
            throw new InvalidOperationException($"--a2a-isolate clones the project for each caller, and {directory} isn't a git repository.");
        if ((await GitAsync(directory, "rev-parse", "--verify", "--quiet", "HEAD")).ExitCode != 0)
            throw new InvalidOperationException("--a2a-isolate clones the project for each caller, and it has no commits yet.");
        var prefix = (await GitAsync(directory, "rev-parse", "--show-prefix")).Stdout.Trim().TrimEnd('/');

        var settings = new JsonObject();
        void Set(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) settings[name] = value; }
        Set("modelId", user?.ModelId);
        Set("endpoint", user?.Endpoint);
        Set("provider", user?.Provider);
        Set("apiKeyEnvVar", user?.ApiKeyEnvVar);

        return new ServeA2AWorkspace(Path.GetRelativePath(root, configPath),
            files.Distinct().ToDictionary(f => Path.GetRelativePath(root, f), File.ReadAllBytes), top.Stdout.Trim(), prefix, ServeA2AKeys.From(config), settings);
    }

    /// <summary>
    /// Writes the team's files to <c>config</c> and a bare copy of the project's current branch to <c>project.git</c> under
    /// <paramref name="folder"/>, replacing what a previous start left. Both are mounted read-only.
    /// </summary>
    public async Task StageAsync(string folder)
    {
        var config = Path.Combine(folder, "config");
        if (Directory.Exists(config)) Directory.Delete(config, recursive: true);
        foreach (var (relative, content) in _files)
        {
            var target = Path.Combine(config, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllBytesAsync(target, content);
        }

        var mirror = Path.Combine(folder, "project.git");
        if (Directory.Exists(mirror)) Directory.Delete(mirror, recursive: true);
        // No hard links: the caller's container must share no file with the project's own repository.
        var clone = await GitAsync(Repository, "clone", "--quiet", "--bare", "--single-branch", "--no-hardlinks", Repository, mirror);
        if (clone.ExitCode != 0)
            throw new InvalidOperationException($"Couldn't copy the project's repository: {ContainerRuntime.Tail(clone.Stderr)}");
    }

    private static bool ReferencesRootedAgentFile(string configPath)
    {
        // Moving the team file moves every relative path with it, so one that stays put is absolute.
        var text  = File.ReadAllText(configPath);
        var here  = TeamConfigLoader.AgentFilePaths(configPath, text);
        var there = TeamConfigLoader.AgentFilePaths(Path.Combine("/fuseraft-elsewhere/a/b/c/d/e/f", Path.GetFileName(configPath)), text);
        return here.Intersect(there, StringComparer.Ordinal).Any();
    }

    private static string CommonFolder(IReadOnlyList<string> files)
    {
        var folder = Path.GetDirectoryName(files[0])!;
        while (!files.All(f => ContainerShell.IsUnder(f, folder))) folder = Path.GetDirectoryName(folder)!;
        return folder;
    }

    private static Task<ProcessResult> GitAsync(string directory, params string[] args) =>
        ProcessHelper.RunAsync("git", args, workingDirectory: directory, timeoutSeconds: 600);
}
