using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using fuseraft.Core.Exceptions;
using fuseraft.Core.Models.Agents;
using Microsoft.Extensions.Logging;

namespace fuseraft.Infrastructure.Agents.Acp;

/// <summary>The two ends of an ACP connection and how to close them.</summary>
public sealed class AcpTransport(TextReader fromAgent, TextWriter toAgent, Func<ValueTask> close,
    Func<Task<string?>>? errorTail = null) : IAsyncDisposable
{
    public TextReader FromAgent { get; } = fromAgent;
    public TextWriter ToAgent { get; } = toAgent;

    /// <summary>The last lines the agent wrote to stderr, once it has stopped writing (or after a second); null when none.</summary>
    public Task<string?> ErrorTailAsync() => errorTail?.Invoke() ?? Task.FromResult<string?>(null);

    public ValueTask DisposeAsync() => close();

    private const int TailLines = 10;

    /// <summary>
    /// Starts <paramref name="config"/>'s program in <paramref name="cwd"/>, inside <paramref name="sandbox"/> when given, and speaks ACP
    /// over its stdin and stdout; stderr goes to the log.
    /// </summary>
    public static AcpTransport Start(AcpAgentConfig config, string agentName, string cwd, ILogger? logger, Plugins.OsSandbox? sandbox = null)
    {
        var (program, prefix) = ResolveProgram(config.Command);
        var args = prefix.Concat(config.Args).ToList();
        if (sandbox is not null) (program, args) = sandbox.Wrap(program, args, cwd);
        var info = new ProcessStartInfo(program)
        {
            WorkingDirectory       = cwd,
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            StandardInputEncoding  = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        foreach (var (name, value) in config.Env) info.Environment[name] = ExpandEnv(value);

        Process process;
        try { process = Process.Start(info) ?? throw new InvalidOperationException("the process didn't start"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new AgentSetupException(
                $"Agent '{agentName}': couldn't start acpAgent command '{config.Command}' ({ex.Message}). " +
                "Install it, or give its full path in acpAgent.command.", ex);
        }

        var tail = new Queue<string>();
        var drained = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                logger?.LogDebug("[acp:{Agent}] {Line}", agentName, line);
                lock (tail)
                {
                    tail.Enqueue(line.Length > 300 ? line[..300] + "…" : line);
                    while (tail.Count > TailLines) tail.Dequeue();
                }
            }
        });

        async Task<string?> ErrorTail()
        {
            await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(1)));
            lock (tail) return tail.Count == 0 ? null : string.Join("\n", tail);
        }

        return new AcpTransport(process.StandardOutput, process.StandardInput, async () =>
        {
            try { process.StandardInput.Close(); } catch { /* already gone */ }
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await process.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch { /* exited meanwhile */ } }
            process.Dispose();
        }, ErrorTail);
    }

    private static readonly Regex EnvToken = new(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled);

    internal static string ExpandEnv(string value) =>
        EnvToken.Replace(value, m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? string.Empty);

    // On Windows an npm-installed agent is a .cmd shim, which Process.Start won't run directly.
    private static (string Program, string[] Prefix) ResolveProgram(string command)
    {
        if (!OperatingSystem.IsWindows() || Path.HasExtension(command) || command.Contains(Path.DirectorySeparatorChar))
            return (command, []);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(dir, command + ".exe"))) return (Path.Combine(dir, command + ".exe"), []);
            foreach (var shim in new[] { ".cmd", ".bat" })
                if (File.Exists(Path.Combine(dir, command + shim)))
                    return ("cmd.exe", ["/d", "/s", "/c", Path.Combine(dir, command + shim)]);
        }
        return (command, []);
    }
}
