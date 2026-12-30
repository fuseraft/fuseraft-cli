using fuseraft.Cli.Commands.Repl;
using Terminal.Gui.Drivers;
using Terminal.Gui.Editor;
using Terminal.Gui.Input;
using Terminal.Gui.Text;

namespace fuseraft.Cli.Tui;

/// <summary>
/// The message being written: Enter sends, Ctrl+J, Alt+Enter or Shift+Enter starts a new line, ↑/↓ at the edges walk history.
/// While it suggests completions (a slash command, a $skill), ↑/↓ choose one and Tab or Enter takes it.
/// </summary>
internal sealed class PromptView : Editor
{
    readonly List<string> _history = [];
    int _index;
    string _draft = "";
    int _start; // where the text the suggestions would replace begins
    string? _dismissed; // the draft as it was when Esc hid the suggestions; they stay hidden until it changes

    /// <summary>The new-line key the hints name. Windows Terminal takes Alt+Enter for full screen, so Windows gets Ctrl+J.</summary>
    public static string NewLineKey => OperatingSystem.IsWindows() ? "Ctrl+J" : "Alt+Enter";

    public PromptView()
    {
        Multiline = true;
        WordWrap = true;
        GutterOptions = GutterOptions.None;
    }

    public PromptCompletion? Completion { get; set; }

    /// <summary>The keys for the prompt's actions.</summary>
    public PromptKeyBindings Keys { get; set; } = PromptKeyBindings.Default;

    /// <summary>Vim's normal and insert modes, when <c>repl.editorMode</c> is vim; null otherwise.</summary>
    public VimEngine? Vim { get; set; }

    /// <summary>Esc: hides the suggestions, else (in vim mode) goes to normal mode.</summary>
    public void Escape()
    {
        if (Suggestions.Count > 0 || Vim is null) { Dismiss(); return; }
        var caret = CaretOffset;
        Vim.Escape(Text, ref caret);
        CaretOffset = caret;
    }

    // A key as vim's engine names it: a printable character, "enter" or "backspace"; null for any other.
    static string? VimKey(Key key) =>
        key.KeyCode == KeyCode.Enter ? "enter"
        : key.KeyCode == KeyCode.Backspace ? "backspace"
        : !key.IsCtrl && !key.IsAlt && key.AsRune.Value is >= ' ' and < char.MaxValue and var rune ? ((char)rune).ToString()
        : null;

    bool VimNormal(Key key)
    {
        // Arrows, Home/End and the like keep working in normal mode.
        if (VimKey(key) is not { } name) return base.OnKeyDown(key);
        var text = Text;
        var caret = CaretOffset;
        var result = Vim!.Key(name, ref text, ref caret);
        if (text != Text) Text = text;
        CaretOffset = Math.Clamp(caret, 0, Text.Length);
        switch (result)
        {
            case VimEngine.Result.Submit:
                return Handle(new Key(KeyCode.Enter), forceSubmit: true);
            case VimEngine.Result.HistoryPrevious when _index > 0:
                return Recall(_index - 1);
            case VimEngine.Result.HistoryNext when _index < _history.Count:
                return Recall(_index + 1);
        }
        return true;
    }

    /// <summary>On ↑ in an empty prompt: the last message queued during the turn, taken back to edit, or null.</summary>
    public Func<string?>? Unqueue { get; set; }

    public IReadOnlyList<Suggestion> Suggestions { get; private set; } = [];

    public int Selected { get; private set; }

    public event Action? SuggestionsChanged;

    public event Action<string>? Sent;

    /// <summary>Messages sent so far, oldest first.</summary>
    public IReadOnlyList<string> History => _history;

    /// <summary>Works out the suggestions for the text before the caret.</summary>
    public void Suggest()
    {
        var typed = Document is null ? "" : Text[..Math.Min(CaretOffset, Text.Length)];
        var (start, items) = typed == _dismissed || Completion is null ? (0, []) : Completion.Suggest(typed);
        if (items.SequenceEqual(Suggestions) && start == _start)
            return;
        (_start, Suggestions, Selected) = (start, items, 0);
        SuggestionsChanged?.Invoke();
    }

    public void Dismiss()
    {
        if (Suggestions.Count == 0)
            return;
        _dismissed = Text[..Math.Min(CaretOffset, Text.Length)];
        Suggest();
    }

    // Replaces what's typed from where the suggestion starts up to the caret.
    void Accept()
    {
        var item = Suggestions[Selected].Text;
        // A skill's name is always followed by its arguments or sent as is, and a file's path by the rest of the
        // message. Not a /command: a space would list its subcommands, and Enter would take the first instead of
        // sending the command. Nor a directory, whose entries come next.
        var done = item.StartsWith('$') || item.StartsWith('@') && !item.EndsWith('/');
        if (done && (CaretOffset >= Text.Length || Text[CaretOffset] != ' '))
            item += " ";
        Document!.Replace(_start, CaretOffset - _start, item);
        CaretOffset = _start + item.Length;
        Suggest();
    }

    /// <summary>Puts <paramref name="text"/> in place of the draft, the caret at its end.</summary>
    public void Replace(string text)
    {
        Text = text;
        CaretOffset = text.Length;
        _index = _history.Count;
    }

    public void Remember(string text)
    {
        if (text.Length > 0 && (_history.Count == 0 || _history[^1] != text))
            _history.Add(text);
        _index = _history.Count;
    }

    /// <summary>Rows the draft takes when wrapped to <paramref name="width"/>.</summary>
    public int Rows(int width) =>
        Text.Split('\n').Sum(line => Math.Max(1, (line.GetColumns() + Math.Max(1, width) - 1) / Math.Max(1, width)));

    protected override bool OnKeyDown(Key key)
    {
        // Typing that came just before this key may not have been looked at yet.
        if (Suggestions.Count > 0)
            Suggest();
        if (Suggestions.Count > 0)
        {
            if (key == Key.CursorUp || key == Key.CursorDown || Keys.Is("historyPrevious", key.KeyCode) || Keys.Is("historyNext", key.KeyCode))
            {
                Selected = (Selected + (key == Key.CursorUp || Keys.Is("historyPrevious", key.KeyCode) ? -1 : 1) + Suggestions.Count) % Suggestions.Count;
                SuggestionsChanged?.Invoke();
                return true;
            }
            if (Keys.Is("acceptSuggestion", key.KeyCode))
            {
                Accept();
                return true;
            }
        }
        // Tab completes; with nothing to complete it does nothing, rather than typing a tab into the message. A paste
        // keeps its tabs.
        if (key.KeyCode == KeyCode.Tab)
            return true;
        var handled = Vim is { Current: VimEngine.Mode.Normal } ? VimNormal(key) : Handle(key);
        Suggest(); // the caret may have moved without the text changing
        return handled;
    }

    bool Handle(Key key, bool forceSubmit = false)
    {
        if (forceSubmit || Keys.Is("submit", key.KeyCode))
        {
            var text = Text.Trim();
            Text = "";
            _draft = "";
            if (text.Length > 0)
                Sent?.Invoke(text);
            return true;
        }
        if (Document is not { } document)
            return base.OnKeyDown(key);
        if (Keys.Is("newline", key.KeyCode))
        {
            Insert("\n");
            return true;
        }
        var line = document.GetLineByOffset(CaretOffset).LineNumber;
        if (Keys.Is("clearLine", key.KeyCode))
        {
            var start = document.GetLineByOffset(CaretOffset).Offset;
            document.Remove(start, CaretOffset - start);
            return true;
        }
        if (Keys.Is("historyPrevious", key.KeyCode) && Text.Length == 0 && Unqueue?.Invoke() is { } queued)
        {
            Replace(queued);
            return true;
        }
        if (Keys.Is("historyPrevious", key.KeyCode) && line == 1 && _index > 0)
            return Recall(_index - 1);
        if (Keys.Is("historyNext", key.KeyCode) && line == document.LineCount && _index < _history.Count)
            return Recall(_index + 1);
        return base.OnKeyDown(key);
    }

    public void Insert(string text)
    {
        var at = CaretOffset;
        Document?.Insert(at, text);
        CaretOffset = at + text.Length;
    }

    bool Recall(int index)
    {
        if (_index == _history.Count)
            _draft = Text;
        _index = index;
        Text = index == _history.Count ? _draft : _history[index];
        CaretOffset = Text.Length;
        return true;
    }
}

/// <summary>A completion the prompt offers: the text it puts in, and a few words on what it is.</summary>
internal sealed record Suggestion(string Text, string Note = "");

/// <summary>
/// Completes slash commands while the first word of the draft is one, then the words some of them take (a subcommand, a
/// theme, a dock), $skill names, and workspace paths after an @.
/// </summary>
internal sealed class PromptCompletion
{
    /// <summary>Rows the list takes at most; it scrolls to keep the chosen one in view.</summary>
    public const int MaxShown = 8;

    /// <summary>The session's skills, for $name.</summary>
    public Func<IReadOnlyList<string>>? Skills { get; set; }

    /// <summary>What a skill takes after its name (its argument-hint), shown beside it.</summary>
    public Func<string, string?>? SkillHint { get; set; }

    public FileIndex? Files { get; set; }

    /// <summary>
    /// What could replace the end of <paramref name="typed"/> (the draft up to the caret): the offset the replaced
    /// text starts at, and the replacements, "/help" for "/he", "on" for "/hitl o", "$review" for "$re", or "@src/"
    /// for "@s".
    /// </summary>
    public (int Start, List<Suggestion> Items) Suggest(string typed)
    {
        if (typed.StartsWith('/') && !typed.Contains('\n'))
        {
            var space = typed.IndexOf(' ');
            if (space < 0)
                return (0, [.. ReplCommands.AllCommandNames
                    .Where(c => c.StartsWith(typed, StringComparison.OrdinalIgnoreCase) && c != typed)
                    .Select(c => new Suggestion(c, ReplCommands.Describe(c)))]);
            var rest = typed[(space + 1)..];
            if (rest.Contains(' '))
                return (0, []);
            return (space + 1, [.. Arguments(typed[..space])
                .Where(s => s.Text.StartsWith(rest, StringComparison.OrdinalIgnoreCase) && s.Text != rest)]);
        }
        if (typed.StartsWith('$') && !typed.Contains(' ') && !typed.Contains('\n'))
            return (0, [.. (Skills?.Invoke() ?? [])
                .Where(s => ("$" + s).StartsWith(typed, StringComparison.OrdinalIgnoreCase) && "$" + s != typed)
                .Select(s => new Suggestion("$" + s, SkillHint?.Invoke(s) ?? ""))]);
        var start = typed.LastIndexOfAny([' ', '\n', '\t']) + 1;
        if (Files is null || start >= typed.Length || typed[start] != '@')
            return (0, []);
        return (start, [.. Files.Complete(typed[(start + 1)..]).Select(p => new Suggestion("@" + p))]);
    }

    // The word a command takes: its subcommands, or a theme, a dock, or what /copy copies.
    static IEnumerable<Suggestion> Arguments(string command) => command.ToLowerInvariant() switch
    {
        "/theme" => [.. Theme.All().Select(t => new Suggestion(t.Name, t.Description)), new("save", "save the current colors as a theme file")],
        "/dock" => Docks.All.Select(d => new Suggestion(d.Name, d.Description)),
        "/copy" => [new("code", "a code block from the last reply")],
        _ => ReplLineReader.SubCommands.TryGetValue(command, out var subs) ? subs.Select(s => new Suggestion(s)) : [],
    };
}
