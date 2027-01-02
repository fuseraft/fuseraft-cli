using System.Runtime.InteropServices;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>podman or docker, with the differences between them that running a container as this user needs.</summary>
internal sealed class ContainerRuntime
{
    internal const string OwnerLabel = "fuseraft.owner";
    private  const int    PullTimeoutSeconds = 1800;

    private readonly IContainerCli _cli;
    private readonly bool _podman;

    private ContainerRuntime(IContainerCli cli, string program, bool podman) => (_cli, Program, _podman) = (cli, program, podman);

    public string Program { get; }

    /// <summary>The configured runtime, else podman, else docker.</summary>
    public static async Task<ContainerRuntime> PickAsync(IContainerCli cli, string? configured)
    {
        string program;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            program = configured.Trim();
            if (program is not ("podman" or "docker"))
                throw new ContainerSandboxException($"The container runtime must be podman or docker, not '{program}'.");
            if (!cli.IsInstalled(program))
                throw new ContainerSandboxException($"{program} isn't installed or isn't on PATH.");
        }
        else if (cli.IsInstalled("podman")) program = "podman";
        else if (cli.IsInstalled("docker")) program = "docker";
        else throw new ContainerSandboxException("Neither podman nor docker is installed. Install one, or turn the container off.");

        // Fedora's `docker` is often podman underneath, which needs podman's user mapping.
        var podman = program == "podman" ||
                     (await cli.RunAsync(program, ["--version"], 15)).Stdout.Contains("podman", StringComparison.OrdinalIgnoreCase);
        return new ContainerRuntime(cli, program, podman);
    }

    public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, int timeoutSeconds, IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default) =>
        _cli.RunAsync(Program, args, timeoutSeconds, environment, cancellationToken);

    /// <summary>What makes files the container creates belong to the user, not to root or a subordinate ID.</summary>
    public async Task<IReadOnlyList<string>> UserArgsAsync()
    {
        var uid = GetUid();
        if (uid == 0) return [];
        if (_podman) return ["--userns=keep-id"];
        var info = await RunAsync(["info", "--format", "{{json .SecurityOptions}}"], 20);
        return info.Stdout.Contains("rootless", StringComparison.OrdinalIgnoreCase) ? [] : ["--user", $"{uid}:{GetGid()}"];
    }

    /// <param name="pulling">Called before a pull, which can take minutes.</param>
    public async Task EnsureImageAsync(string image, Action pulling)
    {
        if ((await RunAsync(["image", "inspect", "--format", "{{.Id}}", image], 30)).ExitCode == 0) return;

        pulling();
        var pull = await RunAsync(["pull", image], PullTimeoutSeconds);
        if (pull.ExitCode != 0)
            throw new ContainerSandboxException($"Couldn't pull {image}: {Tail(pull.Stderr)} Check the image name, and that this machine can reach its registry.");
    }

    /// <summary>
    /// Removes containers labelled <paramref name="label"/> that a crashed fuseraft of this host left behind, as
    /// <paramref name="owners"/> proves: only those whose owner is registered there and whose lock it can take. A container
    /// it can't prove that of (another host, namespace or user, an unreadable label, an older fuseraft's) is kept.
    /// Returns the names of containers an older fuseraft labelled, which only their user can remove.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReapAsync(string label, ContainerOwners owners)
    {
        var oldFormat = new List<string>();
        try
        {
            if (owners.Host is null) return oldFormat;
            var ps = await RunAsync(["ps", "-a", "--filter", $"label={label}", "--format", "{{.Names}}"], 20);
            if (ps.ExitCode != 0) return oldFormat;

            var byOwner = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            // A container that couldn't be inspected may belong to any owner: none is retired this time, so none of its
            // containers is left with a label whose registration is gone.
            var unaccounted = false;
            foreach (var name in Lines(ps.Stdout))
            {
                // One container at a time: a missing label prints an empty line, which would pair every later label with the wrong container.
                var inspect = await RunAsync(["inspect", "--format", $"{{{{index .Config.Labels \"{OwnerLabel}\"}}}}", name], 20);
                if (inspect.ExitCode != 0)
                {
                    unaccounted = true;
                    continue;
                }
                switch (ContainerOwners.Parse(inspect.Stdout, out var id, out var host))
                {
                    case ContainerOwners.LabelKind.Current when host == owners.Host:
                        (byOwner.TryGetValue(id, out var names) ? names : byOwner[id] = []).Add(name);
                        break;
                    case ContainerOwners.LabelKind.OldFormat:
                        oldFormat.Add(name);
                        break;
                }
            }

            foreach (var (id, names) in byOwner)
            {
                using var dead = owners.TryClaimDead(id);
                if (dead is null) continue;
                var removedAll = true;
                foreach (var name in names)
                    removedAll &= Gone(await RemoveAsync(name));
                if (removedAll && !unaccounted) dead.RetireOnDispose();
            }
        }
        catch (Exception) { /* best effort: a container left behind is only wasted memory */ }
        return oldFormat;
    }

    /// <summary>What to tell the user about containers an older fuseraft left, which aren't removed for them.</summary>
    public string? OldFormatNotice(IReadOnlyList<string> names) => names.Count == 0 ? null :
        $"Found {names.Count} container{(names.Count == 1 ? "" : "s")} an older fuseraft started ({string.Join(", ", names)}). " +
        $"fuseraft can't tell whether {(names.Count == 1 ? "it's" : "they're")} still in use, so it leaves them. If nothing uses them, remove them with `{Program} rm -f {string.Join(" ", names)}`.";

    public Task<ProcessResult> RemoveAsync(string name) =>
        RunAsync(_podman && Program == "podman" ? ["rm", "-f", "-t", "0", name] : ["rm", "-f", name], 30);

    /// <summary>Removes a container this process started; until it's gone, its owner's registration outlives the process.</summary>
    public async Task<ProcessResult> RemoveAsync(string name, ContainerOwners owners)
    {
        var result = await RemoveAsync(name);
        if (Gone(result)) owners.Removed(name);
        return result;
    }

    // A container started with --rm can stop and vanish before it's removed: that's gone too.
    internal static bool Gone(ProcessResult result) =>
        result.ExitCode == 0 || result.Stderr.Contains("no such container", StringComparison.OrdinalIgnoreCase);

    private static List<string> Lines(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    internal static string Tail(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 400 ? trimmed : "…" + trimmed[^400..];
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    [DllImport("libc", EntryPoint = "getgid")]
    private static extern uint GetGid();
}
