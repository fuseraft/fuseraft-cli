using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Display;
using fuseraft.Core.Models;
using Spectre.Console;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Drivers;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace fuseraft.Cli.Tui;

/// <summary>
/// The full-screen REPL: the transcript, the prompt below it (or above it, after /dock top), and a status line. The
/// REPL runs on a background task and reaches the screen through <see cref="IReplScreen"/>; everything that touches a
/// view goes through Ui().
/// </summary>
/// <remarks>
/// While it runs, <see cref="AnsiConsole.Console"/> writes into the transcript instead of the terminal, so every
/// command and message keeps the look Spectre gives it on a plain terminal. <c>Console.Out</c> is left alone: it's
/// how Terminal.Gui reaches the terminal.
/// </remarks>
internal sealed partial class ReplTui : IReplScreen
{
    const int MaxPromptRows = 10;

    // A paste longer than this (or than the prompt's rows) is folded into a mark.
    const int FoldedChars = 2000;

    // How long typing has to stop before a panel takes keys, so a "y" typed into the draft never answers an approval.
    static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(400);

    // How long without a key before the user has probably looked away, and the bell rings when they're needed.
    internal static readonly TimeSpan Away = TimeSpan.FromSeconds(10);

    readonly IApplication _app;
    readonly Transcript _transcript = new();
    readonly TuiRenderer _renderer;
    readonly IAnsiConsole _console;
    readonly Channel<string?> _sent = Channel.CreateUnbounded<string?>(); // null ends the session
    readonly List<string> _queued = []; // sent during a turn, to run after it, oldest first
    readonly Dictionary<string, string> _pasted = []; // what each folded paste's mark stands for
    readonly SemaphoreSlim _panelTurn = new(1, 1);
    readonly Runnable _top;
    readonly TranscriptView _view;
    readonly Transcript _outputText = new();
    readonly TranscriptView _outputView;
    int? _output; // which kept output the viewer shows, while it's open
    string? _find; // what Ctrl+F is looking for, while it's open
    int? _found; // the transcript line of the match it's on
    readonly RuleView _rule;
    readonly Label _caret;
    readonly PromptView _prompt;
    readonly PromptCompletion _completion = new();
    readonly SuggestView _suggest;
    readonly QueueView _queue;
    readonly PanelView _panel;
    readonly StatusView _status;
    DateTime _lastInterrupt;
    DateTime _lastKey = DateTime.UtcNow;
    readonly bool _bell;
    Dock _dock;
    ReplStatus? _shown;
    readonly RedrawRequest _redraw;

    static bool Colored => Environment.GetEnvironmentVariable("NO_COLOR") is null;

    /// <summary>A real terminal on both ends; piped input or output gets the line-based REPL.</summary>
    public static bool Supported => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    public Func<bool>? Interrupt { private get; set; }
    public Func<string, string?>? RunNow { private get; set; }

    public Func<string, bool>? Interject { private get; set; }

    public int Width => Math.Max(20, _app.Screen.Width - 1 - 2 * Margin);

    internal const int MaxMargin = 8, DefaultMargin = 2;
    readonly int _margin;

    /// <summary>The blank columns at each side, dropped when the terminal is too narrow to spare them.</summary>
    int Margin => MarginFor(_app.Screen.Width, _margin);

    internal static int MarginFor(int screenWidth, int margin) => screenWidth - 2 * margin >= 60 ? margin : 0;

    /// <summary>The session's skills, for $name completion.</summary>
    public Func<IReadOnlyList<string>>? Skills { set => _completion.Skills = value; }
    public Func<string, string?>? SkillHint { set => _completion.SkillHint = value; }

    /// <summary>The workspace's files, for @ completion.</summary>
    public FileIndex? Files { set => _completion.Files = value; }

    /// <summary>The prompt's keys, and vim's modes when <paramref name="vim"/> is set; the caret shows the mode.</summary>
    public void ConfigureEditor(PromptKeyBindings keys, bool vim) => Ui(() =>
    {
        _prompt.Keys = keys;
        _prompt.Vim = vim ? new VimEngine() : null;
        if (_prompt.Vim is { } engine)
            engine.ModeChanged += mode => Ui(() => _caret.Text = mode == VimEngine.Mode.Normal ? "N" : "›");
        _caret.Text = "›";
    });

    ReplTui(IApplication app, ColorSystem colors, ReplDefaultsConfig settings)
    {
        _app = app;
        _bell = settings.Bell ?? true;
        _margin = Math.Clamp(settings.Margin ?? DefaultMargin, 0, MaxMargin);
        _renderer = new TuiRenderer(_transcript, () => Width);
        _console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi        = AnsiSupport.Yes,
            ColorSystem = Colored ? (ColorSystemSupport)colors : ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out         = new AnsiConsoleOutput(_transcript),
        });
        _console.Profile.Capabilities.Links   = false;
        _console.Profile.Capabilities.Unicode = true;

        _top = new Runnable { Width = Dim.Fill(), Height = Dim.Fill() };
        _view = new TranscriptView(_transcript)
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            MousePositionTracking = true,
            // A tool's line or the thinking's opens its output, however far back, so nobody has to catch it with Ctrl+O;
            // a folded group's line opens or closes the group.
            Opener = line => _renderer.OutputOf(line) is int output ? () => ShowOutput(output) : _renderer.ToggleOf(line),
        };
        _redraw = new RedrawRequest(_app.Invoke, _view.SetNeedsDraw);
        _outputView = new TranscriptView(_outputText) { X = 0, Y = 0, Width = Dim.Fill(), Visible = false };
        _rule = new RuleView { X = 0, Width = Dim.Fill(), Height = 1 };
        _caret = new Label { X = 0, Text = "›", Width = 2, Height = 1 };
        Paint();
        _prompt = new PromptView { X = 2, Width = Dim.Fill() };
        _suggest = new SuggestView { X = 0, Width = Dim.Fill(), Visible = false };
        _queue = new QueueView { X = 0, Width = Dim.Fill(), Visible = false };
        _panel = new PanelView { X = 0, Width = Dim.Fill(), Visible = false };
        _status = new StatusView { X = 0, Width = Dim.Fill(), Height = 1 };
        _top.Add(_view, _outputView, _queue, _suggest, _rule, _caret, _prompt, _panel, _status);

        _view.Scrolled = () => _rule.Below = _view.Below;
        _view.Wheeled = _outputView.Wheeled = () => _lastKey = DateTime.UtcNow;
        _prompt.Sent += text =>
        {
            _prompt.Remember(text);
            Send(text);
            _view.Follow();
        };
        // After the edit has settled; the editor reports a change before its text reflects all of it.
        _prompt.ContentChanged += (_, _) => _app.AddTimeout(TimeSpan.Zero, () =>
        {
            _prompt.Suggest();
            Layout();
            return false;
        });
        _prompt.Completion = _completion;
        _prompt.Unqueue = Unqueue;
        _prompt.SuggestionsChanged += () =>
        {
            _suggest.Show(_prompt.Suggestions, _prompt.Selected);
            Layout();
        };
        _transcript.Changed += _redraw.Request;
        _outputText.Changed += () => Ui(_outputView.SetNeedsDraw);
        _app.Keyboard.KeyDown += OnKey;
        _app.Paste += (_, e) =>
        {
            // The editor doesn't take pastes itself; a field in the panel does.
            if (!_prompt.HasFocus)
                return;
            _prompt.Insert(Fold(e.Text.ReplaceLineEndings("\n")));
            e.Handled = true;
        };
        _app.AddTimeout(TimeSpan.FromSeconds(1), () =>
        {
            _renderer.Tick();
            return true;
        });
        _app.ScreenChanged += (_, _) => Layout();
        if (settings.Dock is { } dock && Docks.Named(dock) is { } docked)
            _dock = docked;
        Layout();
    }

    /// <summary>
    /// Runs <paramref name="repl"/> inside the TUI, then prints the transcript to the terminal once it closes so the
    /// session stays in the scrollback.
    /// </summary>
    public static async Task<int> RunAsync(Func<ReplTui, Task<int>> repl)
    {
        // Asked of the terminal before Terminal.Gui owns it: the answer is read from stdin.
        _ = ThemeDetector.IsLightBackground;
        var settings = UserConfigStore.Load().Config?.Repl ?? new ReplDefaultsConfig();
        var (themeFiles, fileWarnings) = Theme.Load(Theme.Dir);
        var (theme, themeWarnings) = Theme.From(settings.Theme, settings.Colors, [.. Theme.BuiltIn, .. themeFiles]);
        Theme.Current = theme;

        var exit = 0;
        ExceptionDispatchInfo? failure = null;
        var colors = AnsiConsole.Profile.Capabilities.ColorSystem;
        var (savedConsole, savedError) = (AnsiConsole.Console, Console.Error);
        ReplTui tui;
        var consoleModes = TerminalRestore.ConsoleModes();
        using (var app = Application.Create())
        {
            app.Init();
            using var onTerminate = TerminalRestore.OnTerminate();
            tui = new ReplTui(app, colors, settings);
            AnsiConsole.Console = tui._console;
            Console.SetError(tui._transcript);
            ReplInput.Screen = tui;
            foreach (var warning in fileWarnings.Concat(themeWarnings))
                AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(warning)}[/]");
            if (settings.Dock is { } dock && Docks.Named(dock) is null)
                AnsiConsole.MarkupLine($"[yellow]⚠ Unknown dock '{Markup.Escape(dock)}'; using the bottom. Positions: {Docks.Names}.[/]");
            Task work = Task.CompletedTask;
            app.AddTimeout(TimeSpan.Zero, () =>
            {
                work = Task.Run(async () =>
                {
                    try
                    {
                        exit = await repl(tui);
                    }
                    catch (Exception e)
                    {
                        failure = ExceptionDispatchInfo.Capture(e);
                    }
                    finally
                    {
                        app.Invoke(() => app.RequestStop());
                    }
                });
                return false;
            });
            try
            {
                app.Run(tui._top);
                await work;
            }
            finally
            {
                ReplInput.Screen = null;
                AnsiConsole.Console = savedConsole;
                Console.SetError(savedError);
            }
        }
        consoleModes.Dispose();
        // Spectre turns off newline auto-return on Windows, where a bare \n then moves down without going back to the first column.
        Console.Out.Write(tui._transcript.Ansi(color: Colored).ReplaceLineEndings());
        Console.Out.Flush();
        failure?.Throw();
        return exit;
    }

    // While a turn runs, a message joins it; a command waits for it to end, and so does a message when nothing can
    // take it (a command is running), queued above the prompt. Otherwise the REPL is waiting for it.
    void Send(string text)
    {
        // Nothing reads it once the session is ending; it's in the history, for ↑ in the next one.
        if (_status.Ending)
        {
            _status.Flash("The session is ending, so that wasn't sent");
            return;
        }
        if (!_status.Working)
        {
            _sent.Writer.TryWrite(text);
            return;
        }
        var command = text.StartsWith('!') || (text.StartsWith('/') && !text.Contains('\n'));
        if (command && text.StartsWith('/') && RunNow?.Invoke(Expand(text)) is { } done)
        {
            _renderer.Line(Accent("› ") + text);
            _renderer.Line(Muted("  " + done));
            return;
        }
        if (!command && Interject?.Invoke(Expand(text)) == true)
        {
            _renderer.Line(Accent("› ") + text);
            return;
        }
        lock (_queued)
            _queued.Add(text);
        ShowQueue();
    }

    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        _renderer.End(turn: true);
        Working(false);
        var text = Dequeue() ?? await _sent.Reader.ReadAsync(ct);
        if (text is null)
            return null;
        _renderer.Line(Accent("› ") + text);
        Working(true);
        return Expand(text);
    }

    string? Dequeue() => Take(first: true);

    // ↑ on an empty prompt: the last message queued comes back to be edited (or sent again, or dropped).
    string? Unqueue() => Take(first: false);

    string? Take(bool first)
    {
        string text;
        lock (_queued)
        {
            if (_queued.Count == 0)
                return null;
            var at = first ? 0 : _queued.Count - 1;
            text = _queued[at];
            _queued.RemoveAt(at);
        }
        ShowQueue();
        return text;
    }

    void ShowQueue()
    {
        List<string> queued;
        lock (_queued)
            queued = [.. _queued];
        Ui(() =>
        {
            _queue.Show(queued);
            Layout();
        });
    }

    /// <summary>The mark a paste too long for the prompt is folded into, or null when it fits.</summary>
    internal static string? PasteMark(string text, int number)
    {
        var lines = text.TrimEnd('\n').Split('\n').Length;
        if (lines <= MaxPromptRows && text.Length <= FoldedChars)
            return null;
        return $"[pasted #{number} · {(lines > 1 ? $"{lines:N0} lines" : $"{text.Length:N0} chars")}]";
    }

    // A long paste goes into the draft as a mark, and what it stands for is put back in when the message is sent.
    string Fold(string text)
    {
        lock (_pasted)
        {
            if (PasteMark(text, _pasted.Count + 1) is not { } mark)
                return text;
            _pasted[mark] = text;
            return mark;
        }
    }

    // What a message says once its folded pastes are put back, each of which Ctrl+O can then show.
    string Expand(string text)
    {
        lock (_pasted)
            foreach (var (mark, pasted) in _pasted)
                if (text.Contains(mark))
                {
                    text = text.Replace(mark, pasted);
                    _renderer.Keep(new ToolOutput(mark.Trim('[', ']'), pasted, Diff: false));
                }
        return text;
    }

    public void Ending() => Ui(() =>
    {
        _status.Ending = true;
        _status.Set("ending the session (saving memories)", working: true);
    });

    public void Status(ReplStatus status) => Ui(() =>
    {
        _shown = status;
        _status.Set(StatusText(status), _status.Working);
    });

    void Working(bool working) => Ui(() =>
    {
        if (_status.Working && !working)
            Ring();
        _status.Set(_shown is null ? "" : StatusText(_shown), working);
    });

    /// <summary>A token count in a few characters: 950, 48.2k, 1.25M.</summary>
    internal static string Count(long n) =>
        n < 1000 ? n.ToString() : n < 999_500 ? $"{n / 1000.0:0.#}k" : $"{n / 1_000_000.0:0.##}M";

    // The model in the accent, then how full the context is, green while compaction is out of reach, yellow when a turn
    // like the last one would get there, and red once it's past; then the session's tokens, and the modes.
    static string StatusText(ReplStatus s)
    {
        if (s.Custom is { } custom) return custom;
        var used = $"{s.Context * 100:0}% context";
        var t = Theme.Current;
        used = s.Level switch
        {
            ContextLevel.Compacting => Paint(t.Error, used),
            ContextLevel.Near => Paint(t.Warning, used),
            _ => Paint(t.Success, used),
        };
        string[] tokens = s.Tokens == 0 ? []
            : [$"{Count(s.Tokens)} tokens" + (s.Cached > 0 && s.Input > 0 ? $" ({s.Cached * 100 / s.Input}% cached)" : "")
                + (s.CostUsd is { } cost ? $" · {fuseraft.Infrastructure.Chat.ModelPricing.Format(cost)}" : "")];
        return string.Join(" · ", [Paint(t.Accent, s.Model), .. TurnsDone(s.Turn), used, .. tokens, .. s.Modes]);
    }

    // Turns finished, like the last turn footer, rather than the number of the one being typed ("turn 5" beside "turn 4").
    internal static string[] TurnsDone(int upcoming) => (upcoming - 1) switch
    {
        <= 0 => [],
        1 => ["1 turn"],
        var n => [$"{n} turns"],
    };

    public void Text(string delta) => _renderer.Text(delta);

    public void Thinking(string delta) => _renderer.Thinking(delta);

    public void EndMessage(bool turn) => _renderer.End(turn);

    public void ToolStarted(string callId, string name, string summary, string? agent = null, string? arguments = null) =>
        _renderer.ToolStarted(callId, name, summary, agent, arguments);

    public void ToolFinished(string callId, string name, bool ok, string result, string? agent = null) =>
        _renderer.ToolFinished(callId, name, ok, result, agent);

    public void FileChanged(string path, int? added, int? removed) => _renderer.FileChanged(path, added, removed);

    public void Keep(string title, string text, bool diff) => _renderer.Keep(new ToolOutput(title, text, diff));

    /// <summary>Whether to ring: the user wants the bell, and hasn't pressed a key for <see cref="Away"/>.</summary>
    internal static bool ShouldRing(bool enabled, DateTime lastKey, DateTime now) => enabled && now - lastKey >= Away;

    // Called on the UI thread, so the bell goes out between frames.
    void Ring()
    {
        if (!ShouldRing(_bell, _lastKey, DateTime.UtcNow))
            return;
        Console.Out.Write('\a');
        Console.Out.Flush();
    }

    // The sequence goes out between frames, so it never lands inside one the driver is writing.
    public string? Copy(string text)
    {
        Ui(() =>
        {
            Console.Out.Write(Clipboard.Osc52(text));
            Console.Out.Flush();
        });
        return Clipboard.CopyNatively(text);
    }

    public string Docked => Docks.Name(_dock);

    public bool Dock(string position)
    {
        if (Docks.Named(position) is not { } dock)
            return false;
        Ui(() =>
        {
            _dock = dock;
            Layout();
        });
        return true;
    }

    public void Repaint() => Ui(() =>
    {
        Paint();
        if (_shown is not null)
            _status.Set(StatusText(_shown), _status.Working);
        _top.SetNeedsDraw();
    });

    // Keys that mean the same everywhere: Ctrl+C, Ctrl+D, Esc (never quits), scrolling the transcript, and Ctrl+O.
    // Alt+↑/↓ move between the messages sent, Ctrl+G writes the draft in $EDITOR, and Ctrl+V pastes the clipboard.
    void OnKey(object? sender, Key key)
    {
        _lastKey = DateTime.UtcNow;
        var ctrlC = key.KeyCode == (KeyCode.C | KeyCode.CtrlMask);
        if (!ctrlC)
        {
            // Any other key disarms a pending Ctrl+C exit, and a hint shown for the last key no longer applies.
            _lastInterrupt = default;
            _status.ClearFlash();
        }
        key.Handled = ctrlC ? Run(CtrlC)
            : key.KeyCode == (KeyCode.O | KeyCode.CtrlMask) ? Run(ToggleOutput)
            : _find is { } find ? FindKey(key, find)
            : _output is { } shown ? OutputKey(key, shown)
            : key.KeyCode == (KeyCode.V | KeyCode.CtrlMask) ? Run(PasteClipboard)
            : key.KeyCode == (KeyCode.F | KeyCode.CtrlMask) ? Run(OpenFind)
            : key.KeyCode == (KeyCode.Home | KeyCode.CtrlMask) ? Run(_view.ScrollToTop)
            : key.KeyCode == (KeyCode.R | KeyCode.CtrlMask) && !_panel.Visible ? Run(() => _ = SearchHistoryAsync())
            : key.KeyCode == (KeyCode.D | KeyCode.CtrlMask) && !_panel.Visible && _prompt.Text.Length == 0 ? Run(EndSession)
            : key == Key.Esc && !_panel.Visible ? Run(_prompt.Escape)
            : key == Key.PageUp || key == Key.PageDown ? Run(() => _view.Page(key == Key.PageUp ? -1 : 1))
            : key.KeyCode == (KeyCode.End | KeyCode.CtrlMask) ? Run(_view.Follow)
            : key.KeyCode == (KeyCode.CursorUp | KeyCode.AltMask) ? Run(() => JumpToMessage(older: true))
            : key.KeyCode == (KeyCode.CursorDown | KeyCode.AltMask) ? Run(() => JumpToMessage(older: false))
            : key.KeyCode == (KeyCode.G | KeyCode.CtrlMask) && !_panel.Visible ? Run(EditDraft)
            : key.Handled;

        static bool Run(Action action)
        {
            action();
            return true;
        }
    }

    // Terminals paste on their own keys (Ctrl+Shift+V, right-click); Ctrl+V reaches us as a key, so read the clipboard.
    // The clipboard tool runs off the UI thread, and the text lands wherever the focus is when it comes back.
    void PasteClipboard() => _ = Task.Run(() =>
    {
        var text = Clipboard.ReadNatively();
        Ui(() =>
        {
            if (string.IsNullOrEmpty(text))
                _status.Flash("Nothing to paste: the clipboard is empty or can't be read here. Use your terminal's paste");
            else if (_prompt.HasFocus)
                _prompt.Insert(Fold(text.ReplaceLineEndings("\n")));
            else if (_panel.Visible && _panel.MostFocused is TextField field)
                field.InsertText(Clipboard.SingleLine(text), false);
        });
    });

    // Ending the session while a turn runs cancels the turn first.
    void EndSession()
    {
        if (_status.Working)
            Interrupt?.Invoke();
        Quit();
    }

    // What was queued would otherwise be read before the end.
    void Quit()
    {
        lock (_queued)
            _queued.Clear();
        ShowQueue();
        _sent.Writer.TryWrite(null);
    }

    // Alt+↑/↓: scrolls to the message sent before (or after) the one in view; past the last, back to following.
    void JumpToMessage(bool older)
    {
        var sent = Sent(_transcript.Lines());
        var from = _view.Anchor;
        var at = older ? sent.FindLastIndex(i => i < from) : sent.FindIndex(i => i > from);
        if (at >= 0)
            _view.ShowLine(sent[at]);
        else if (!older)
            _view.Follow();
        else
            _status.Flash(sent.Count == 0 ? "No messages sent yet" : "That's the first message");
    }

    /// <summary>The transcript lines that start a message the user sent, oldest first.</summary>
    internal static List<int> Sent(List<List<Span>> lines) =>
        [.. lines.Select((line, i) => (Text: line.Count > 0 ? line[0].Text : "", i)).Where(l => l.Text.StartsWith("› ")).Select(l => l.i)];

    // Ctrl+C cancels the running turn, or else closes or clears what's open; twice in a row on an empty prompt exits.
    // An open question is answered as Esc would answer it first, so the turn behind it can stop.
    void CtrlC()
    {
        if (_panel.Visible)
            _panel.Dismiss();
        if (Interrupt?.Invoke() == true)
        {
            DropQueued();
            return;
        }
        if (_panel.Visible)
            return;
        if (_find is not null)
            CloseFind();
        else if (_output is not null)
            CloseOutput();
        else if (_prompt.Text.Length > 0)
            _prompt.Text = "";
        else if (DateTime.UtcNow - _lastInterrupt < TimeSpan.FromSeconds(2))
            Quit();
        else
        {
            _lastInterrupt = DateTime.UtcNow;
            _status.Flash("Press Ctrl+C again to exit", TimeSpan.FromSeconds(2));
        }
    }

    // Cancelling a turn drops what was sent to run after it.
    void DropQueued()
    {
        int dropped;
        lock (_queued)
        {
            dropped = _queued.Count;
            _queued.Clear();
        }
        while (_sent.Reader.TryRead(out var text))
            if (text is not null)
                dropped++;
        if (dropped == 0)
            return;
        ShowQueue();
        _renderer.Line(Muted($"  (dropped {dropped} message{(dropped == 1 ? "" : "s")} queued for after the turn)"));
    }

    // The prompt's area grows with the draft (or the panel), and the transcript gets what's left.
    void Layout()
    {
        // The margin is the conversation's; the prompt and status line sit flush with the rule, which runs edge to edge.
        var margin = Margin;
        foreach (var view in new View[] { _view, _outputView })
        {
            view.X = margin;
            view.Width = Dim.Fill(margin);
        }
        foreach (var view in new View[] { _caret, _suggest, _queue, _panel, _status })
        {
            view.X = 0;
            if (view != _caret) view.Width = Dim.Fill();
        }
        _prompt.X = 2;
        _prompt.Width = Dim.Fill();
        var promptWidth = _app.Screen.Width - 2;
        if (_prompt.Viewport.Y > 0 && _prompt.Rows(promptWidth) <= MaxPromptRows)
            _prompt.Viewport = _prompt.Viewport with { Y = 0 };
        var rows = _panel.Visible ? _panel.Needed() : Math.Clamp(_prompt.Rows(promptWidth), 1, MaxPromptRows);
        var suggested = _panel.Visible ? 0 : Math.Min(_prompt.Suggestions.Count, PromptCompletion.MaxShown);
        var frame = Arrange(_dock, _app.Screen.Height, rows, suggested, _queue.Rows);
        _queue.Visible = _queue.Rows > 0;
        _queue.Y = frame.Queue;
        _queue.Height = _queue.Rows;
        _suggest.Visible = suggested > 0;
        _suggest.Y = frame.Suggest;
        _suggest.Height = suggested;
        _view.Y = _outputView.Y = frame.Transcript;
        _view.Height = _outputView.Height = frame.TranscriptHeight;
        _rule.Y = frame.Rule;
        _caret.Y = _prompt.Y = _panel.Y = frame.Prompt;
        _prompt.Height = _panel.Height = rows;
        _status.Y = frame.Status;
        _console.Profile.Width = Width;
        _top.SetNeedsLayout();
    }

    /// <summary>The row each part starts on, and how many rows the transcript gets.</summary>
    internal readonly record struct Frame(int Transcript, int TranscriptHeight, int Queue, int Suggest, int Rule, int Prompt, int Status);

    /// <summary>
    /// Lays out a screen <paramref name="height"/> rows tall, with <paramref name="rows"/> for the prompt (or panel),
    /// <paramref name="suggested"/> suggestions and <paramref name="queued"/> queued messages. Docked at the bottom:
    /// transcript, queue, suggestions, rule, prompt, status line. At the top it's the mirror image.
    /// </summary>
    internal static Frame Arrange(Dock dock, int height, int rows, int suggested, int queued = 0)
    {
        var transcript = Math.Max(0, height - rows - 2 - suggested - queued);
        return dock == Tui.Dock.Top
            ? new(rows + 2 + suggested + queued, transcript, rows + 2 + suggested, rows + 2, rows + 1, 1, 0)
            : new(0, transcript, transcript, transcript + queued, transcript + queued + suggested, transcript + queued + suggested + 1, height - 1);
    }

    void Ui(Action action) => _app.Invoke(action);

    // The screen in the theme's text colors, which the views inherit, and the caret in its accent.
    void Paint()
    {
        var plain = Styled.Plain;
        _top.SetScheme(new Scheme(plain) { Focus = plain, Editable = plain, Active = plain });
        _caret.SetScheme(new Scheme(Styled.Accent));
    }

    static string Accent(string s) => Paint(Theme.Current.Accent, s);

    static string Muted(string s) => Paint(Theme.Current.Muted, s);

    static string Paint(string code, string s) => code.Length == 0 || s.Length == 0 ? s : $"\e[{code}m{s}\e[0m";
}
