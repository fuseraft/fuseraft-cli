using System.Text.RegularExpressions;
using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Terminal-presentation utilities (spinner, drip-print, ANSI stripping) used both by turn
/// execution and by the subagent REPL commands. Extracted from <see cref="ReplTurn"/> — these
/// take no <see cref="ReplSessionContext"/> and were already independently consumed by
/// <c>ReplCommands.Agents.cs</c> for <c>/diagnose</c>/<c>/explore</c>/<c>/locate</c>-style
/// subagent commands, unrelated to turn execution.
/// </summary>
internal static class ReplConsole
{
    /// <summary>What starts each of the model's replies, so they stand apart from everything else; drawn in the accent color.</summary>
    internal const string ReplyMark = "◆";

    /// <summary>The reply mark as Spectre markup, with the space after it.</summary>
    internal const string ReplyMarkup = "[bold cyan]" + ReplyMark + "[/] ";

    /// <summary>Runs <paramref name="action"/> with its console output thrown away, for the bridge, where stdout is the JSON stream.</summary>
    internal static async Task QuietlyAsync<T>(Func<Task<T>> action)
    {
        var savedOut     = Console.Out;
        var savedConsole = AnsiConsole.Console;
        Console.SetOut(TextWriter.Null);
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(TextWriter.Null), Ansi = AnsiSupport.No });
        try { await action(); }
        finally
        {
            Console.SetOut(savedOut);
            AnsiConsole.Console = savedConsole;
        }
    }

    internal static readonly string[] SpinnerFrames = OperatingSystem.IsWindows()
        ? ["-", "\\", "|", "/"]
        : ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    // Drip-prints text character by character so large chunks don't pop in all at once.
    // Skips the delay when output is redirected (e.g. piped to a file).
    internal static async Task WriteChunkSmoothAsync(string text, CancellationToken ct)
    {
        // The full-screen REPL owns the terminal: stdout bypasses its transcript, so a subagent's report was painted
        // over the screen and lost. It streams into the transcript as Markdown, like a reply.
        if (ReplInput.Screen is { } screen)
        {
            screen.Text(text);
            return;
        }
        if (Console.IsOutputRedirected || text.Length == 0)
        {
            Console.Write(text);
            return;
        }
        foreach (var ch in text)
        {
            Console.Write(ch);
            await Task.Delay(2, ct);
        }
    }

    /// <summary>Ends a report streamed with <see cref="WriteChunkSmoothAsync"/>, so what follows starts its own line.</summary>
    internal static void EndStreamedReport() => ReplInput.Screen?.EndMessage(turn: false);

    // Set while some other code path (a human-approval prompt, most notably) needs
    // exclusive, uncorrupted control of the terminal. RunSpinnerAsync polls this every
    // tick and skips its own write for as long as it's non-zero, so a multi-line prompt
    // printed elsewhere isn't clobbered by the next 80ms `\r\x1b[2K<frame>` redraw — see
    // SuspendSpinner's doc comment for the bug this fixes.
    private static int _suspendCount;

    internal static Task RunSpinnerAsync(string label, CancellationToken ct, DateTime? startedAt = null) =>
        RunSpinnerAsync(() => label, ct, startedAt);

    /// <summary>Runs the spinner with a label read on every frame, so a caller can change it while it spins.</summary>
    /// <summary>Set by <c>fuseraft exec</c> when stderr is a file or pipe: a spinner there is only noise in the log.</summary>
    internal static volatile bool NoSpinners;

    internal static async Task RunSpinnerAsync(Func<string> label, CancellationToken ct, DateTime? startedAt = null)
    {
        // The TUI's status line has its own spinner and timer, and its transcript shows each tool call.
        if (ReplInput.Screen is not null || NoSpinners)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { }
            return;
        }

        var i = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (Volatile.Read(ref _suspendCount) > 0)
                {
                    await Task.Delay(80, ct);
                    continue;
                }

                var elapsed = startedAt.HasValue
                    ? $" ({(int)(DateTime.UtcNow - startedAt.Value).TotalSeconds}s)"
                    : string.Empty;
                var frame = SpinnerFrames[i % SpinnerFrames.Length];
                var text  = $"{frame} {label()}{elapsed}";

                // Clamp to one terminal line so the text never wraps. When a line wraps,
                // the subsequent \r\x1b[2K only clears the continuation line and leaves
                // the first visual line as a ghost — producing the multi-line cascade.
                // Guard against Console.WindowWidth failing on non-interactive consoles.
                if (!Console.IsOutputRedirected)
                {
                    var width = 0;
                    try { width = Console.WindowWidth; } catch { }
                    if (width > 4 && text.Length > width - 1)
                        text = text[..(width - 2)] + "…";
                }

                // \r   — move to column 0
                // \x1b[2K — erase entire line (prevents leftover chars when label shrinks)
                Console.Write($"\r\x1b[2K\x1b[2m{text}\x1b[0m");
                i++;
                await Task.Delay(80, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    // Not on redirected output: there it's a pipe, often a JSON bridge (`run --bridge`), whose next line it would corrupt.
    internal static void ClearSpinnerLine()
    {
        if (ReplInput.Screen is null && !Console.IsOutputRedirected)
            Console.Write("\r\x1b[2K");
    }

    /// <summary>
    /// Wipes a transient status written with <c>AnsiConsole.Markup</c> (e.g. "saving memory…") off the current line:
    /// through Spectre's writer, so it reaches the TUI's transcript when that's where the text went.
    /// </summary>
    internal static void ClearLine(int width)
    {
        var writer = AnsiConsole.Profile.Out.Writer;
        writer.Write($"\r{new string(' ', width)}\r");
        writer.Flush();
    }

    /// <summary>
    /// Suspends the spinner's own writes for the lifetime of the returned token, clearing
    /// the current spinner line first so a prompt can render into a clean line instead of
    /// racing the spinner's next ~80ms redraw.
    /// </summary>
    /// <remarks>
    /// Bug this fixes: <c>RunSpinnerAsync</c> runs on its own background task and writes
    /// <c>\r\x1b[2K&lt;frame&gt;</c> on a timer with zero coordination with anything else
    /// touching the console. Every <c>IHumanApprovalService</c> approval prompt is a
    /// blocking <c>Console.Write</c> + <c>Console.ReadLine()</c> issued from inside a tool
    /// call, i.e. while that same turn's "fusing…" spinner is still ticking — so the very
    /// next spinner frame silently erases and overwrites the prompt line. The process is
    /// still correctly blocked on <c>Console.ReadLine()</c> underneath (confirmed via a real
    /// REPL session: near-zero CPU for many minutes, and a blind "y"+Enter unblocks it) — the
    /// prompt is just invisible, so a real user sees what looks like an indefinite hang with
    /// no visible question, not something they'd know to answer.
    ///
    /// Safe to call even when no spinner is currently running (idle sessions, orchestration
    /// callers with no spinner concept) — it degrades to a harmless line-clear. Nestable: the
    /// spinner only resumes once every suspension has been disposed.
    /// </remarks>
    internal static IDisposable SuspendSpinner()
    {
        if (Interlocked.Increment(ref _suspendCount) == 1)
        {
            ClearSpinnerLine();
        }
        return new SpinnerSuspension();
    }

    private sealed class SpinnerSuspension : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Decrement(ref _suspendCount);
        }
    }

    // Strips ANSI escape sequences (CSI colour codes, OSC sequences, etc.)
    // from text captured while AnsiConsole runs in no-colour mode.  The
    // pattern is intentionally broad so residual escape bytes do not leak
    // into the JSON token emitted to the webview.
    private static readonly Regex _ansiPattern =
        new(@"\x1b(?:\[[^m]*m|\][^\x07]*\x07|[()][AB012]|[=>])", RegexOptions.Compiled);

    internal static string StripAnsi(string text) => _ansiPattern.Replace(text, string.Empty);
}
