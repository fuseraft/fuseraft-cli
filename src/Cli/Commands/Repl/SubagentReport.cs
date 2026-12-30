using System.Text;
using fuseraft.Cli.Display;
using Spectre.Console;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Shows a subagent's report as a reply is shown: tokens to the bridge, Markdown streaming into the full-screen
/// transcript, a spinner then Markdown on a plain terminal, and the text as it comes when output is piped.
/// </summary>
internal sealed class SubagentReport
{
    private readonly bool _json;
    private readonly bool _holds;
    private readonly string? _header;
    private readonly CancellationTokenSource? _spin;
    private readonly Task _spinTask;
    private readonly StringBuilder _held = new();
    private bool _shown;

    /// <param name="header">Markup shown above the report, or null for none.</param>
    public SubagentReport(bool jsonMode, string spinnerLabel, string? header)
        : this(jsonMode, spinnerLabel, header, holds: !jsonMode && HoldsUntilDone) { }

    internal SubagentReport(bool jsonMode, string spinnerLabel, string? header, bool holds)
    {
        _json = jsonMode;
        _holds = holds;
        _header = header;
        _spin = jsonMode ? null : new CancellationTokenSource();
        _spinTask = _spin is null ? Task.CompletedTask : ReplConsole.RunSpinnerAsync(spinnerLabel, _spin.Token);
    }

    // A plain terminal renders a reply once it's whole, so its Markdown can be laid out; the full-screen REPL styles it
    // as it streams, and piped output gets the text as it comes.
    private static bool HoldsUntilDone => ReplInput.Screen is null && !Console.IsOutputRedirected;

    /// <summary>The text a plain terminal is holding until the report ends.</summary>
    internal string Held => _held.ToString();

    public async Task ChunkAsync(string chunk, CancellationToken cancellationToken)
    {
        if (_json)
        {
            _shown = true;
            ReplJsonBridge.Emit(new { type = "token", text = chunk });
            return;
        }
        if (_holds)
        {
            _held.Append(chunk);
            return;
        }
        if (!_shown)
        {
            _shown = true;
            await StopSpinnerAsync();
            if (_header is not null) AnsiConsole.MarkupLine(_header);
        }
        await ReplConsole.WriteChunkSmoothAsync(chunk, cancellationToken);
    }

    /// <summary>Stops the spinner and shows what a plain terminal held; true when any of the report was shown.</summary>
    public async Task<bool> EndAsync()
    {
        await StopSpinnerAsync();
        if (_holds && _held.ToString().Trim().Length > 0)
        {
            _shown = true;
            if (_header is not null) AnsiConsole.MarkupLine(_header);
            AnsiConsole.Write(MarkdownRenderer.Render(_held.ToString().Trim(), lead: ReplConsole.ReplyMarkup));
            _held.Clear();
        }
        else if (!_json)
            ReplConsole.EndStreamedReport();
        return _shown;
    }

    private async Task StopSpinnerAsync()
    {
        if (_spin is null || _spin.IsCancellationRequested) return;
        _spin.Cancel();
        await _spinTask;
        ReplConsole.ClearSpinnerLine();
    }
}
