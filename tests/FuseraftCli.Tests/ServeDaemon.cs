using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using fuseraft.Core;

namespace FuseraftCli.Tests;

/// <summary>A real `fuseraft serve` process for tests: started with only the variables it needs, driven over its attach socket.</summary>
internal sealed class ServeDaemon : IDisposable
{
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);

    private readonly StringBuilder _log = new();

    public Process Process { get; }
    public string SocketPath { get; }

    private ServeDaemon(Process process, string socketPath)
    {
        Process = process;
        SocketPath = socketPath;
    }

    /// <summary>Starts `fuseraft serve -c <paramref name="team"/>` in <paramref name="workDir"/> with HOME at <paramref name="home"/>, and waits for its socket.</summary>
    public static async Task<ServeDaemon> StartAsync(string workDir, string home, string team, string socketPath, IReadOnlyDictionary<string, string>? env = null, IEnumerable<string>? extraArgs = null)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "fuseraft"))
        {
            WorkingDirectory = workDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "serve", "-c", team, "--socket", socketPath, "--http-port", FreePort().ToString() }.Concat(extraArgs ?? []))
            start.ArgumentList.Add(arg);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        start.Environment["HOME"] = home;
        start.Environment[FuseraftPaths.HomeOverrideEnvVar] = home;
        if (Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host)
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        else if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
            start.Environment["DOTNET_ROOT"] = root;
        foreach (var (name, value) in env ?? new Dictionary<string, string>())
            start.Environment[name] = value;

        var daemon = new ServeDaemon(Process.Start(start)!, socketPath);
        daemon.Process.OutputDataReceived += (_, e) => { lock (daemon._log) daemon._log.AppendLine(e.Data); };
        daemon.Process.ErrorDataReceived += (_, e) => { lock (daemon._log) daemon._log.AppendLine(e.Data); };
        daemon.Process.BeginOutputReadLine();
        daemon.Process.BeginErrorReadLine();

        var deadline = DateTime.UtcNow + Wait;
        while (!File.Exists(socketPath))
        {
            if (daemon.Process.HasExited) throw new InvalidOperationException($"serve exited with {daemon.Process.ExitCode}:\n{daemon.Output}");
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"serve never opened its socket:\n{daemon.Output}");
            await Task.Delay(50);
        }
        return daemon;
    }

    public string Output
    {
        get { lock (_log) return _log.ToString(); }
    }

    /// <summary>Sends <paramref name="task"/> on its own connection, approves what it asks, and returns its session and result.</summary>
    public async Task<(string Session, JsonObject Result)> RunTaskAsync(string task, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Wait);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), timeout.Token);
        await using var stream = new NetworkStream(client, ownsSocket: false);
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { AutoFlush = true };
        await writer.WriteLineAsync(task.AsMemory(), timeout.Token);
        string? session = null;
        while (await reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (JsonNode.Parse(line) is not JsonObject message) continue;
            switch (message["type"]?.GetValue<string>())
            {
                case "queued":
                    session = message["sessionId"]?.GetValue<string>();
                    break;
                case "approval_request":
                    await writer.WriteLineAsync("{\"type\":\"approval_response\",\"approved\":true}".AsMemory(), timeout.Token);
                    break;
                case "result":
                    return (session ?? message["sessionId"]!.GetValue<string>(), message);
            }
        }
        throw new InvalidOperationException($"the daemon closed the connection before the task's result:\n{Output}");
    }

    /// <summary>Sends a signal and waits for the daemon to exit; false if it outlived <paramref name="within"/>.</summary>
    public bool Stop(string signal = "TERM", TimeSpan? within = null)
    {
        if (Process.HasExited) return true;
        using (var kill = Process.Start("kill", [$"-{signal}", Process.Id.ToString()])) kill.WaitForExit();
        return Process.WaitForExit(within ?? TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        if (!Process.HasExited && !Stop()) Process.Kill(entireProcessTree: true);
        Process.Dispose();
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>What a Linux process holds, read from /proc, for resource checks.</summary>
internal static class ProcFs
{
    /// <summary>The pids whose command line contains <paramref name="marker"/>.</summary>
    public static List<int> Matching(string marker)
    {
        var found = new List<int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                var cmdline = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ');
                if (cmdline.Contains(marker, StringComparison.Ordinal) && !IsZombie(pid)) found.Add(pid);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>Every live descendant of <paramref name="root"/>.</summary>
    public static List<int> Descendants(int root)
    {
        var parents = new Dictionary<int, int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            if (Status(pid, "PPid") is { } ppid && int.TryParse(ppid, out var parent) && !IsZombie(pid)) parents[pid] = parent;
        }
        var result = new List<int>();
        var frontier = new Queue<int>([root]);
        while (frontier.TryDequeue(out var p))
            foreach (var (child, parent) in parents)
                if (parent == p) { result.Add(child); frontier.Enqueue(child); }
        return result;
    }

    public static int OpenFiles(int pid) => Directory.GetFileSystemEntries($"/proc/{pid}/fd").Length;

    public static int Threads(int pid) => int.Parse(Status(pid, "Threads") ?? "0");

    /// <summary>Resident memory in kB.</summary>
    public static long Rss(int pid) => long.Parse((Status(pid, "VmRSS") ?? "0 kB").Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);

    /// <summary>Open TCP sockets of <paramref name="pid"/>: its socket fds that /proc/net/tcp{,6} lists.</summary>
    public static int TcpSockets(int pid)
    {
        var inodes = new HashSet<string>();
        foreach (var table in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
            if (File.Exists(table))
                foreach (var line in File.ReadLines(table).Skip(1))
                    if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 9 } cols) inodes.Add(cols[9]);
        var count = 0;
        foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
        {
            try
            {
                if (new FileInfo(fd).LinkTarget is { } target && target.StartsWith("socket:[", StringComparison.Ordinal)
                    && inodes.Contains(target[8..^1])) count++;
            }
            catch (IOException) { }
        }
        return count;
    }

    private static bool IsZombie(int pid) => Status(pid, "State")?.StartsWith('Z') == true;

    private static string? Status(int pid, string field)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
                if (line.StartsWith(field + ":", StringComparison.Ordinal)) return line[(field.Length + 1)..].Trim();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }
}
