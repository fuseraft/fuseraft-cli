using System.Drawing;
using fuseraft.Cli.Tui;
using Terminal.Gui.Input;

namespace FuseraftCli.Tests;

public sealed class TranscriptViewTests
{
    private readonly Transcript _transcript = new();
    private readonly List<List<Span>> _opened = [];

    // A view four rows high on six one-row lines and the empty line after them, following, so it shows d, e, f and "".
    private (TranscriptView View, Dictionary<string, List<Span>> Lines) ViewOf(params string[] clickable)
    {
        var lines = new[] { "a", "b", "c", "d", "e", "f" }.ToDictionary(text => text, text => _transcript.AddLine(text));
        var view = new TranscriptView(_transcript)
        {
            Frame = new Rectangle(0, 0, 30, 4),
            MousePositionTracking = true,
            Opener = line => clickable.Any(text => ReferenceEquals(lines[text], line)) ? () => _opened.Add(line) : null,
        };
        return (view, lines);
    }

    private static Mouse At(MouseFlags flags, int x, int y) => new() { Flags = flags, Position = new Point(x, y) };

    [Fact]
    public void Clicking_a_line_that_opens_something_opens_that_line()
    {
        var (view, lines) = ViewOf("e");

        Assert.True(view.RaiseMouseEvent(At(MouseFlags.LeftButtonClicked, 3, 1)));

        Assert.Same(lines["e"], Assert.Single(_opened));
    }

    [Fact]
    public void Clicking_a_line_that_opens_nothing_is_left_alone()
    {
        var (view, _) = ViewOf("e");

        Assert.False(view.RaiseMouseEvent(At(MouseFlags.LeftButtonClicked, 3, 0)));
        Assert.False(view.RaiseMouseEvent(At(MouseFlags.LeftButtonClicked, 3, 3)));

        Assert.Empty(_opened);
    }

    [Fact]
    public void A_click_after_scrolling_opens_the_line_now_under_it()
    {
        var (view, lines) = ViewOf("a");
        view.ScrollToTop();

        view.RaiseMouseEvent(At(MouseFlags.LeftButtonClicked, 0, 0));

        Assert.Same(lines["a"], Assert.Single(_opened));
    }

    [Fact]
    public void Every_row_of_a_wrapped_line_opens_it()
    {
        var wrapped = _transcript.AddLine(new string('x', 50));
        var view = new TranscriptView(_transcript)
        {
            Frame = new Rectangle(0, 0, 30, 3),
            Opener = line => ReferenceEquals(line, wrapped) ? () => _opened.Add(line) : null,
        };

        view.RaiseMouseEvent(At(MouseFlags.LeftButtonClicked, 5, 0));
        view.RaiseMouseEvent(At(MouseFlags.LeftButtonClicked, 5, 1));

        Assert.Equal(2, _opened.Count);
        Assert.All(_opened, line => Assert.Same(wrapped, line));
    }

    [Fact]
    public void Hovering_marks_only_a_line_that_opens_something()
    {
        var (view, _) = ViewOf("e");

        view.RaiseMouseEvent(At(MouseFlags.PositionReport, 3, 1));
        Assert.Equal(4, view.Hovered);

        view.RaiseMouseEvent(At(MouseFlags.PositionReport, 3, 0));
        Assert.Null(view.Hovered);
    }

    [Fact]
    public void Scrolling_under_a_still_mouse_moves_the_mark_to_what_is_now_under_it()
    {
        var (view, _) = ViewOf("d", "a");
        view.RaiseMouseEvent(At(MouseFlags.PositionReport, 3, 0));
        Assert.Equal(3, view.Hovered);

        view.RaiseMouseEvent(At(MouseFlags.WheeledUp, 3, 0));

        Assert.Equal(0, view.Hovered);
    }
}
