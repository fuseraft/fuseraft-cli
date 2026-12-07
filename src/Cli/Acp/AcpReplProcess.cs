using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Storage;

namespace fuseraft.Cli.Acp;

/// <summary>The REPL a session runs on, as lines of the JSON bridge each way.</summary>
internal interface IReplProcess : IAsyncDisposable
{
    /// <summary>The next stdout line; null once the REPL has exited.</summary>
    Task<string?> ReadLineAsync();

    Task WriteLineAsync(string line);

    /// <summary>Closes the REPL's input so it saves and exits, and kills it if it hasn't within <paramref name="grace"/>.</summary>
    Task CloseAsync(TimeSpan grace);
}

/// <summary>Starts a REPL: in <c>cwd</c>, resuming <c>resumeId</c> when set, with the client's MCP servers.</summary>
internal delegate IReplProcess ReplLauncher(string cwd, string? resumeId, IReadOnlyList<McpServerConfig> mcpServers);

/// <summary><c>fuseraft repl --vscode</c> as a child process: the same session the VS Code panel and fuseraft-web run.</summary>
internal sealed class AcpReplProcess : IReplProcess
{
    private readonly Process _process;

    private AcpReplProcess(Process process) => _process = process;

    /// <summary>A launcher that passes <paramref name="replArgs"/> (<c>--model</c>, <c>--yolo</c>, …) to every REPL.</summary>
    public static ReplLauncher Launcher(IReadOnlyList<string> replArgs) => (cwd, resumeId, mcpServers) =>
    {
        var args = new List<string> { "repl", "--vscode", "--no-banner" };
        if (resumeId is not null) args.AddRange(["--resume", resumeId]);
        args.AddRange(replArgs);

        var psi = SelfStartInfo(args);
        psi.WorkingDirectory       = cwd;
        psi.RedirectStandardInput  = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError  = true;
        psi.StandardInputEncoding  = new UTF8Encoding(false);
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding  = Encoding.UTF8;
        psi.UseShellExecute        = false;
        psi.Environment[ReplJsonBridge.DiffsEnvVar] = "1";
        // ACP has no question UI; without this the REPL never offers the model ask_user.
        psi.Environment.Remove(JsonBridgeHumanApprovalService.QuestionsEnvVar);
        if (mcpServers.Count > 0)
        {
            var inherited = ManagedMcpServers.Load(out _);
            psi.Environment[ManagedMcpServers.EnvVar] = JsonSerializer.Serialize(ManagedMcpServers.Merge(mcpServers, inherited));
        }

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the fuseraft REPL.");
        // Its logs are the agent's logs: editors show the agent's stderr.
        _ = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
                await Console.Error.WriteLineAsync(line);
        });
        return new AcpReplProcess(process);
    };

    /// <summary>
    /// Starts <c>fuseraft &lt;args&gt;</c> on the JSON bridge in <paramref name="cwd"/>, with <paramref name="env"/> set (a null
    /// value removes the variable). Its stderr lines go to <paramref name="stderr"/>.
    /// </summary>
    internal static IReplProcess Start(IReadOnlyList<string> args, string cwd,
        IReadOnlyDictionary<string, string?> env, Action<string> stderr)
    {
        var psi = SelfStartInfo(args);
        psi.WorkingDirectory       = cwd;
        psi.RedirectStandardInput  = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError  = true;
        psi.StandardInputEncoding  = new UTF8Encoding(false);
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding  = Encoding.UTF8;
        psi.UseShellExecute        = false;
        foreach (var (key, value) in env)
        {
            if (value is null) psi.Environment.Remove(key);
            else psi.Environment[key] = value;
        }

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the fuseraft REPL.");
        _ = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync() is { } line) stderr(line);
        });
        return new AcpReplProcess(process);
    }

    /// <summary>This fuseraft, run again: the apphost, or <c>dotnet fuseraft.dll</c> when that's how it was started.</summary>
    internal static ProcessStartInfo SelfStartInfo(IEnumerable<string> args)
    {
        var self = Environment.ProcessPath ?? "fuseraft";
        var psi  = new ProcessStartInfo(self);
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            Assembly.GetEntryAssembly()?.Location is { Length: > 0 } dll)
            psi.ArgumentList.Add(dll);
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        return psi;
    }

    public Task<string?> ReadLineAsync() => _process.StandardOutput.ReadLineAsync();

    public async Task WriteLineAsync(string line)
    {
        await _process.StandardInput.WriteLineAsync(line);
        await _process.StandardInput.FlushAsync();
    }

    public async Task CloseAsync(TimeSpan grace)
    {
        try { _process.StandardInput.Close(); } catch (IOException) { }
        using var timeout = new CancellationTokenSource(grace);
        try { await _process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) await CloseAsync(TimeSpan.FromSeconds(5));
        _process.Dispose();
    }
}
