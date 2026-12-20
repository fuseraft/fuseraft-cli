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

    /// <summary>Labels a container with the process that started it, so one a crash left behind can be told from one in use.</summary>
    public static string CurrentOwner()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return $"{Environment.ProcessId}:{self.StartTime.ToUniversalTime().Ticks}";
    }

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

    public Task<ProcessResult> RunAsync(IReadOnlyList<string> args, int timeoutSeconds, IReadOnlyDictionary<string, string>? environment = null) =>
        _cli.RunAsync(Program, args, timeoutSeconds, environment);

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

    /// <summary>Removes containers labelled <paramref name="label"/> whose fuseraft process is gone: one that crashed or was killed never removed its own.</summary>
    public async Task ReapAsync(string label)
    {
        try
        {
            var ps = await RunAsync(["ps", "-a", "--filter", $"label={label}", "--format", "{{.Names}}"], 20);
            var names = Lines(ps.Stdout);
            if (ps.ExitCode != 0 || names.Count == 0) return;

            var owners = Lines((await RunAsync(["inspect", "--format", $"{{{{index .Config.Labels \"{OwnerLabel}\"}}}}", .. names], 20)).Stdout);
            for (var i = 0; i < names.Count && i < owners.Count; i++)
                if (!OwnerAlive(owners[i]))
                    await RemoveAsync(names[i]);
        }
        catch (Exception) { /* best effort: a leftover container is only wasted memory */ }
    }

    public Task<ProcessResult> RemoveAsync(string name) =>
        RunAsync(_podman && Program == "podman" ? ["rm", "-f", "-t", "0", name] : ["rm", "-f", name], 30);

    internal static bool OwnerAlive(string owner)
    {
        var parts = owner.Trim().Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var pid) || !long.TryParse(parts[1], out var ticks)) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks == ticks;
        }
        catch (Exception) { return false; }
    }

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
