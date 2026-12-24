namespace fuseraft.Cli.Tui;

/// <summary>
/// A useful subset of vim for the prompt: normal and insert modes, motions (h l j k w b e 0 ^ $ gg G), operators with
/// motions (d c y, dd cc yy, diw ciw), x X D C s S r p P u, counts, and i a I A o O to insert. Works on text and a caret.
/// </summary>
internal sealed class VimEngine
{
    public enum Mode { Insert, Normal }

    public enum Result { Handled, PassThrough, Submit, HistoryPrevious, HistoryNext }

    public Mode Current { get; private set; } = Mode.Insert;
    public event Action<Mode>? ModeChanged;

    string _pending = "";
    string _register = "";
    bool _linewise;
    readonly Stack<(string Text, int Caret)> _undo = new();

    public void Escape(string text, ref int caret)
    {
        _pending = "";
        if (Current == Mode.Normal) return;
        // Leaving insert mode steps back onto the last character typed, as vim does.
        if (caret > 0 && caret > LineStart(text, caret)) caret--;
        Set(Mode.Normal);
    }

    /// <summary>Normal mode without moving the caret.</summary>
    internal void Normal() => Set(Mode.Normal);

    void Set(Mode mode)
    {
        if (Current == mode) return;
        Current = mode;
        ModeChanged?.Invoke(mode);
    }

    /// <summary>
    /// Applies one key in normal mode: a printable character, or "enter", "backspace". In insert mode every key
    /// passes through to the editor.
    /// </summary>
    public Result Key(string key, ref string text, ref int caret)
    {
        if (Current == Mode.Insert) return Result.PassThrough;
        if (key == "enter") { _pending = ""; return Result.Submit; }
        if (key == "backspace") { _pending = ""; caret = Math.Max(0, caret - 1); return Result.Handled; }
        if (key.Length != 1) { _pending = ""; return Result.Handled; }

        _pending += key;
        var (count, command) = SplitCount(_pending);
        if (command.Length == 0) return Result.Handled; // only a count so far

        var result = Run(count, command, ref text, ref caret, out var complete);
        if (complete) _pending = "";
        caret = Math.Clamp(caret, 0, text.Length);
        return result;
    }

    static (int Count, string Command) SplitCount(string pending)
    {
        var i = 0;
        while (i < pending.Length && char.IsDigit(pending[i]) && !(i == 0 && pending[i] == '0')) i++;
        return (i == 0 ? 1 : int.Parse(pending[..i]), pending[i..]);
    }

    Result Run(int count, string cmd, ref string text, ref int caret, out bool complete)
    {
        complete = true;
        switch (cmd)
        {
            case "i": Set(Mode.Insert); return Result.Handled;
            case "a": if (caret < LineEnd(text, caret)) caret++; Set(Mode.Insert); return Result.Handled;
            case "I": caret = FirstNonBlank(text, caret); Set(Mode.Insert); return Result.Handled;
            case "A": caret = LineEnd(text, caret); Set(Mode.Insert); return Result.Handled;
            case "o": Save(text, caret); { var end = LineEnd(text, caret); text = text.Insert(end, "\n"); caret = end + 1; } Set(Mode.Insert); return Result.Handled;
            case "O": Save(text, caret); { var start = LineStart(text, caret); text = text.Insert(start, "\n"); caret = start; } Set(Mode.Insert); return Result.Handled;
            case "x":
            {
                var end = Math.Min(LineEnd(text, caret), caret + count);
                if (end > caret) { Save(text, caret); Yank(text[caret..end], false); text = text.Remove(caret, end - caret); }
                caret = StayOnLine(text, caret);
                return Result.Handled;
            }
            case "X":
            {
                var start = Math.Max(LineStart(text, caret), caret - count);
                if (start < caret) { Save(text, caret); Yank(text[start..caret], false); text = text.Remove(start, caret - start); caret = start; }
                return Result.Handled;
            }
            case "D": return Change(ref text, ref caret, caret, LineEnd(text, caret), insert: false);
            case "C": return Change(ref text, ref caret, caret, LineEnd(text, caret), insert: true);
            case "s": return Change(ref text, ref caret, caret, Math.Min(LineEnd(text, caret), caret + count), insert: true);
            case "S": return Change(ref text, ref caret, FirstNonBlank(text, caret), LineEnd(text, caret), insert: true);
            case "p": case "P": Put(cmd == "P", count, ref text, ref caret); return Result.Handled;
            case "u":
                if (_undo.Count > 0) (text, caret) = _undo.Pop();
                return Result.Handled;
            case "j": case "k":
            {
                var line = LineIndex(text, caret);
                var target = line + (cmd == "j" ? count : -count);
                var lines = text.Split('\n').Length;
                if (target < 0) return Result.HistoryPrevious;
                if (target >= lines) return Result.HistoryNext;
                caret = MoveToLine(text, caret, target);
                return Result.Handled;
            }
            case "g": complete = false; return Result.Handled;
            case "r": complete = false; return Result.Handled;
            case "d": case "c": case "y": complete = false; return Result.Handled;
            case "di": case "ci": case "yi": complete = false; return Result.Handled;
        }

        if (cmd.Length == 2 && cmd[0] == 'r')
        {
            if (caret < LineEnd(text, caret)) { Save(text, caret); text = text.Remove(caret, 1).Insert(caret, cmd[1].ToString()); }
            return Result.Handled;
        }
        if (cmd == "gg") { caret = 0; return Result.Handled; }
        if (cmd.Length == 2 && cmd[0] == 'g') return Result.Handled;

        // An operator and what it acts on.
        if (cmd[0] is 'd' or 'c' or 'y' && cmd.Length >= 2)
        {
            var op = cmd[0];
            var target = cmd[1..];
            if (target == op.ToString())
                return Linewise(op, count, ref text, ref caret);
            if (target is "iw")
            {
                var (start, end) = InnerWord(text, caret);
                return Operate(op, ref text, ref caret, start, end);
            }
            if (target == "i") { complete = false; return Result.Handled; }
            var to = Motion(target, count, text, caret);
            if (to is null) return Result.Handled;
            var (from, until) = caret <= to.Value ? (caret, to.Value) : (to.Value, caret);
            // e is inclusive, and cw changes to the end of the word, as in vim.
            if (target == "e" || (op == 'c' && target == "w")) until = target == "w" ? WordEndExclusive(text, caret, count) : Math.Min(text.Length, until + 1);
            if (target == "$") until = LineEnd(text, caret);
            return Operate(op, ref text, ref caret, from, until);
        }

        if (Motion(cmd, count, text, caret) is { } moved)
        {
            caret = moved;
            return Result.Handled;
        }
        return Result.Handled; // unknown: ignore it, as vim beeps
    }

    Result Change(ref string text, ref int caret, int start, int end, bool insert)
    {
        if (end > start) { Save(text, caret); Yank(text[start..end], false); text = text.Remove(start, end - start); }
        caret = start;
        if (insert) Set(Mode.Insert); else caret = StayOnLine(text, caret);
        return Result.Handled;
    }

    Result Operate(char op, ref string text, ref int caret, int start, int end)
    {
        if (end <= start) return Result.Handled;
        if (op == 'y') { Yank(text[start..end], false); caret = start; return Result.Handled; }
        return Change(ref text, ref caret, start, end, insert: op == 'c');
    }

    Result Linewise(char op, int count, ref string text, ref int caret)
    {
        var first = LineIndex(text, caret);
        var lines = text.Split('\n').ToList();
        var last = Math.Min(lines.Count - 1, first + count - 1);
        var taken = string.Join('\n', lines.GetRange(first, last - first + 1));
        Yank(taken, true);
        if (op == 'y') return Result.Handled;
        Save(text, caret);
        if (op == 'c')
        {
            lines.RemoveRange(first, last - first + 1);
            lines.Insert(first, "");
            text = string.Join('\n', lines);
            caret = Offset(lines, first);
            Set(Mode.Insert);
            return Result.Handled;
        }
        lines.RemoveRange(first, last - first + 1);
        if (lines.Count == 0) lines.Add("");
        text = string.Join('\n', lines);
        caret = FirstNonBlank(text, Offset(lines, Math.Min(first, lines.Count - 1)));
        return Result.Handled;
    }

    void Put(bool before, int count, ref string text, ref int caret)
    {
        if (_register.Length == 0) return;
        Save(text, caret);
        var payload = string.Concat(Enumerable.Repeat(_register, count));
        if (_linewise)
        {
            var at = before ? LineStart(text, caret) : LineEnd(text, caret);
            var insert = before ? payload + "\n" : "\n" + payload;
            text = text.Insert(at, insert);
            caret = before ? at : at + 1;
            return;
        }
        var pos = before || text.Length == 0 ? caret : Math.Min(text.Length, caret + 1);
        text = text.Insert(pos, payload);
        caret = pos + payload.Length - 1;
    }

    void Yank(string taken, bool linewise) => (_register, _linewise) = (taken, linewise);

    void Save(string text, int caret)
    {
        _undo.Push((text, caret));
        if (_undo.Count > 200) { var keep = _undo.Take(100).Reverse().ToList(); _undo.Clear(); foreach (var s in keep) _undo.Push(s); }
    }

    static int? Motion(string m, int count, string text, int caret)
    {
        var pos = caret;
        switch (m)
        {
            case "h": return Math.Max(LineStart(text, caret), caret - count);
            case "l": return Math.Min(Math.Max(LineStart(text, caret), LineEnd(text, caret) - 1), caret + count);
            case "0": return LineStart(text, caret);
            case "^": return FirstNonBlank(text, caret);
            case "$": return Math.Max(LineStart(text, caret), LineEnd(text, caret) - 1);
            case "G": return LineStart(text, text.Length);
            case "w": for (var i = 0; i < count; i++) pos = NextWord(text, pos); return pos;
            case "b": for (var i = 0; i < count; i++) pos = PrevWord(text, pos); return pos;
            case "e": for (var i = 0; i < count; i++) pos = WordEnd(text, pos); return pos;
            default: return null;
        }
    }

    static int Class(char c) => char.IsWhiteSpace(c) ? 0 : char.IsLetterOrDigit(c) || c == '_' ? 1 : 2;

    static int NextWord(string t, int p)
    {
        if (p >= t.Length) return t.Length;
        var c = Class(t[p]);
        while (p < t.Length && Class(t[p]) == c && c != 0) p++;
        while (p < t.Length && Class(t[p]) == 0) p++;
        return p;
    }

    static int PrevWord(string t, int p)
    {
        if (p <= 0) return 0;
        p--;
        while (p > 0 && Class(t[p]) == 0) p--;
        var c = Class(t[p]);
        while (p > 0 && Class(t[p - 1]) == c) p--;
        return p;
    }

    static int WordEnd(string t, int p)
    {
        if (p >= t.Length - 1) return Math.Max(0, t.Length - 1);
        p++;
        while (p < t.Length && Class(t[p]) == 0) p++;
        if (p >= t.Length) return t.Length - 1;
        var c = Class(t[p]);
        while (p + 1 < t.Length && Class(t[p + 1]) == c) p++;
        return p;
    }

    // Where cw stops: the end of the word under the caret (plus count - 1 more words), not the next word's start.
    static int WordEndExclusive(string t, int p, int count)
    {
        var end = p;
        for (var i = 0; i < count; i++)
        {
            if (end < t.Length && Class(t[end]) == 0) { while (end < t.Length && Class(t[end]) == 0) end++; continue; }
            var c = end < t.Length ? Class(t[end]) : 0;
            while (end < t.Length && Class(t[end]) == c && c != 0) end++;
            if (i < count - 1) while (end < t.Length && Class(t[end]) == 0) end++;
        }
        return end;
    }

    static (int Start, int End) InnerWord(string t, int p)
    {
        if (t.Length == 0) return (0, 0);
        p = Math.Min(p, t.Length - 1);
        var c = Class(t[p]);
        var start = p;
        while (start > 0 && Class(t[start - 1]) == c && t[start - 1] != '\n') start--;
        var end = p;
        while (end < t.Length && Class(t[end]) == c && t[end] != '\n') end++;
        return (start, end);
    }

    static int LineStart(string t, int p) => p <= 0 ? 0 : t.LastIndexOf('\n', Math.Min(p, t.Length) - 1) + 1;

    static int LineEnd(string t, int p)
    {
        var i = t.IndexOf('\n', Math.Min(p, t.Length));
        return i < 0 ? t.Length : i;
    }

    static int FirstNonBlank(string t, int p)
    {
        var i = LineStart(t, p);
        var end = LineEnd(t, p);
        while (i < end && char.IsWhiteSpace(t[i])) i++;
        return i;
    }

    static int StayOnLine(string t, int p) =>
        p >= LineEnd(t, p) && p > LineStart(t, p) ? LineEnd(t, p) - 1 : p;

    static int LineIndex(string t, int p) => t[..Math.Min(p, t.Length)].Count(c => c == '\n');

    static int Offset(List<string> lines, int line) => lines.Take(line).Sum(l => l.Length + 1);

    static int MoveToLine(string t, int p, int line)
    {
        var column = p - LineStart(t, p);
        var lines = t.Split('\n').ToList();
        var start = Offset(lines, line);
        return start + Math.Min(column, Math.Max(0, lines[line].Length - 1));
    }
}
