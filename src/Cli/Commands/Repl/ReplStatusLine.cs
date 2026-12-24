using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Your own status line: <c>repl.statusLine</c> names a command that gets the status as JSON on stdin and prints the line
/// to show. A command that fails, prints nothing or takes over two seconds leaves the built-in line.
/// </summary>
internal static partial class ReplStatusLine
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private const int MaxLength = 500;

    /// <summary>The JSON the command reads.</summary>
    public static string Payload(ReplStatus status, string cwd, string sessionId) => JsonSerializer.Serialize(new
    {
        model = status.Model,
        turn = status.Turn,
        context = Math.Round(status.Context, 4),
        level = status.Level.ToString().ToLowerInvariant(),
        modes = status.Modes,
        inputTokens = status.Input,
        outputTokens = status.Output,
        cachedInputTokens = status.Cached,
        costUsd = status.CostUsd,
        cwd,
        sessionId,
    });

    /// <summary>The line the command printed, cleaned for the status bar; null when it gave nothing usable.</summary>
    public static async Task<string?> RunAsync(IReadOnlyList<string> command, string json, string cwd, CancellationToken cancellationToken)
    {
        if (command.Count == 0 || string.IsNullOrWhiteSpace(command[0])) return null;
        var start = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = cwd, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in command.Skip(1)) start.ArgumentList.Add(arg);
        Process? process;
        try { process = Process.Start(start); } catch { return null; }
        if (process is null) return null;
        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await process.StandardInput.WriteAsync(json); process.StandardInput.Close(); } catch (IOException) { }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return null;
            }
            return process.ExitCode == 0 ? Clean(await stdout) : null;
        }
    }

    /// <summary>The first non-blank line, with colors (SGR codes) kept and every other control sequence dropped.</summary>
    internal static string? Clean(string output)
    {
        var line = output.Split('\n').Select(l => l.TrimEnd('\r')).FirstOrDefault(l => l.Trim().Length > 0);
        if (line is null) return null;
        line = NonColorEscape().Replace(line, "");
        line = new string(line.Where(c => c == '\u001b' || !char.IsControl(c)).ToArray());
        if (line.Length > MaxLength) line = line[..MaxLength];
        line = line.Trim();
        return line.Length == 0 ? null : line;
    }

    // Any escape sequence that isn't a color: cursor moves, OSC titles and links, and lone ESCs.
    [GeneratedRegex(@"\u001b\[[0-9;?]*[A-Za-ln-z@`]|\u001b\][^\u0007\u001b]*(\u0007|\u001b\\)?|\u001b(?!\[[0-9;]*m)")]
    private static partial Regex NonColorEscape();
}
