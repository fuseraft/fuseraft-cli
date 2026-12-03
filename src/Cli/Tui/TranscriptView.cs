using System.Drawing;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.Text;
using Terminal.Gui.ViewBase;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace fuseraft.Cli.Tui;

/// <summary>The transcript, word-wrapped to the view's width. It follows new output unless the user has scrolled up.</summary>
sealed class TranscriptView(Transcript transcript) : View
{
    readonly List<List<Span>> _rows = [];
    readonly List<int> _starts = []; // the row each transcript line starts on
    int _width = -1;
    int _version = -1;
    int _removals;
    int _top;
    bool _follow = true;
    int _reported;
    int? _shown; // the line ShowLine last scrolled to, until the view is scrolled some other way
    int? _hovered; // the line under the mouse, when clicking it opens something

    /// <summary>Raised when <see cref="Below"/> changes: on a scroll, or when output arrives or goes while scrolled up.</summary>
    public Action? Scrolled { get; set; }

    string? _highlight;

    /// <summary>Text drawn in reverse wherever it appears, ignoring case: what Ctrl+F is looking for.</summary>
    public string? Highlight
    {
        get => _highlight;
        set
        {
            _highlight = value;
            SetNeedsDraw();
        }
    }

    /// <summary>Scrolls so transcript line <paramref name="line"/> sits a third of the way down.</summary>
    public void ShowLine(int line)
    {
        Sync();
        if (line >= _starts.Count)
            return;
        var last = Math.Max(0, _rows.Count - Viewport.Height);
        _top = Math.Clamp(_starts[line] - Viewport.Height / 3, 0, last);
        _follow = _top >= last;
        _shown = line;
        SetNeedsDraw();
        Scrolled?.Invoke();
    }

    /// <summary>
    /// The transcript line the view is on: the one <see cref="ShowLine"/> went to, else the one a third of the way down,
    /// or past the end while following.
    /// </summary>
    public int Anchor
    {
        get
        {
            Sync();
            if (_shown is { } shown)
                return shown;
            if (_follow)
                return int.MaxValue;
            var at = _starts.BinarySearch(_top + Viewport.Height / 3);
            return at >= 0 ? at : Math.Max(0, ~at - 1);
        }
    }

    /// <summary>Raised when the user scrolls with the mouse.</summary>
    public Action? Wheeled { get; set; }

    /// <summary>
    /// What clicking a transcript line does, or null where a click does nothing. A line a click opens is underlined while
    /// the mouse is over it. Set <see cref="View.MousePositionTracking"/> too, or the view never hears where the mouse is.
    /// </summary>
    public Func<List<Span>, Action?>? Opener { get; set; }

    /// <summary>Rows below the bottom of the view, when the user has scrolled up.</summary>
    public int Below => _follow ? 0 : Math.Max(0, _rows.Count - _top - Viewport.Height);

    public void Page(int direction) => ScrollBy(direction * Math.Max(1, Viewport.Height - 2));

    public void ScrollToTop()
    {
        _shown = null;
        _follow = false;
        _top = 0;
        SetNeedsDraw();
        Scrolled?.Invoke();
    }

    public void Follow()
    {
        _shown = null;
        _follow = true;
        SetNeedsDraw();
        Scrolled?.Invoke();
    }

    public void ScrollBy(int rows)
    {
        Sync();
        var last = Math.Max(0, _rows.Count - Viewport.Height);
        _top = Math.Clamp((_follow ? last : _top) + rows, 0, last);
        _shown = null;
        _follow = _top >= last;
        SetNeedsDraw();
        Scrolled?.Invoke();
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (mouse.Flags.HasFlag(MouseFlags.WheeledUp) || mouse.Flags.HasFlag(MouseFlags.WheeledDown))
        {
            ScrollBy(mouse.Flags.HasFlag(MouseFlags.WheeledUp) ? -3 : 3);
            Wheeled?.Invoke();
            // What's under the mouse moved, though the mouse didn't.
            Hover(mouse.Position);
            return true;
        }
        if (mouse.Flags.HasFlag(MouseFlags.LeftButtonClicked) && OpenerAt(mouse.Position) is { } open)
        {
            open();
            return true;
        }
        if (mouse.Flags.HasFlag(MouseFlags.PositionReport))
        {
            Hover(mouse.Position);
            return true;
        }
        return false;
    }

    protected override void OnMouseLeave() => Hover(null);

    /// <summary>The transcript line underlined under the mouse, if any.</summary>
    internal int? Hovered => _hovered;

    void Hover(Point? position)
    {
        var line = OpenerAt(position) is null ? null : LineAt(position);
        if (line == _hovered)
            return;
        _hovered = line;
        SetNeedsDraw();
    }

    Action? OpenerAt(Point? position) =>
        Opener is { } opener && LineAt(position) is { } line && transcript.LineAt(line) is { } spans ? opener(spans) : null;

    // The transcript line drawn at <paramref name="position"/>, or null below the last.
    int? LineAt(Point? position)
    {
        if (position is not { } at)
            return null;
        Sync();
        var row = Top() + at.Y;
        if (at.Y < 0 || row >= _rows.Count)
            return null;
        var found = _starts.BinarySearch(row);
        return found >= 0 ? found : ~found - 1;
    }

    // Following, or the transcript shrank (a hidden diff) under where the user had scrolled to.
    int Top()
    {
        var last = Math.Max(0, _rows.Count - Viewport.Height);
        return _follow ? last : Math.Min(_top, last);
    }

    // The rows the line under the mouse is drawn on, when a click opens it.
    (int From, int To) HoveredRows() => _hovered is int h && h < _starts.Count
        ? (_starts[h], h + 1 < _starts.Count ? _starts[h + 1] : _rows.Count)
        : (0, 0);

    protected override bool OnDrawingContent(DrawContext? context)
    {
        Sync();
        var height = Viewport.Height;
        var plain = Styled.Plain;
        _top = Top();
        var (hoverFrom, hoverTo) = HoveredRows();
        for (var i = 0; i < height; i++)
        {
            Move(0, i);
            var used = 0;
            var row = _top + i < _rows.Count ? _rows[_top + i] : [];
            var hovered = _top + i >= hoverFrom && _top + i < hoverTo;
            var started = false; // underlined from the first character that isn't indent, so the line reads as one link
            foreach (var (text, style, marked) in Marked(row, _highlight))
            {
                var attribute = Styled.Of(style, plain);
                started |= text.Trim().Length > 0;
                if (hovered && started)
                    attribute = attribute with { Style = attribute.Style | TextStyle.Underline };
                SetAttribute(marked ? Styled.Marked(attribute) : attribute);
                AddStr(text);
                used += text.GetColumns();
            }
            // A row that ends in an empty span is filled with its background, as a code block is.
            SetAttribute(row is [.., { Text.Length: 0 } fill] ? Styled.Of(fill.Style, plain) : plain);
            if (used < Viewport.Width)
                AddStr(new string(' ', Viewport.Width - used));
        }
        if (Below != _reported)
        {
            _reported = Below;
            Scrolled?.Invoke();
        }
        return true;
    }

    /// <summary>A row's spans, split where <paramref name="find"/> starts and ends, each piece marked when it's part of a match.</summary>
    internal static IEnumerable<(string Text, Style Style, bool Marked)> Marked(List<Span> row, string? find)
    {
        var text = string.Concat(row.Select(s => s.Text));
        var marked = new bool[text.Length];
        if (!string.IsNullOrEmpty(find))
            for (var at = text.IndexOf(find, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(find, at + find.Length, StringComparison.OrdinalIgnoreCase))
                Array.Fill(marked, true, at, find.Length);
        var pos = 0;
        foreach (var span in row)
        {
            for (int start = 0, end; start < span.Text.Length; start = end)
            {
                var m = marked[pos + start];
                for (end = start; end < span.Text.Length && marked[pos + end] == m; end++) { }
                yield return (span.Text[start..end], span.Style, m);
            }
            pos += span.Text.Length;
        }
    }

    // Rewraps everything when the width changes or lines were taken out; otherwise only from the first line that may
    // have changed: the last one (which may have grown), or the start of a streamed message that was redrawn.
    void Sync()
    {
        var width = Viewport.Width;
        if (width == _width && transcript.Version == _version && transcript.Removals == _removals)
            return;
        if (width != _width || transcript.Removals != _removals)
        {
            _width = width;
            _removals = transcript.Removals;
            _rows.Clear();
            _starts.Clear();
            _hovered = null;
        }
        var (version, from, lines) = transcript.Since(_starts.Count);
        _version = version;
        if (from < _starts.Count)
        {
            _rows.RemoveRange(_starts[from], _rows.Count - _starts[from]);
            _starts.RemoveRange(from, _starts.Count - from);
        }
        foreach (var line in lines)
        {
            _starts.Add(_rows.Count);
            _rows.AddRange(Transcript.Wrap(line, width));
        }
    }
}
