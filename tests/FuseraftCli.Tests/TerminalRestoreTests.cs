using System.Text;
using fuseraft.Cli.Tui;

namespace FuseraftCli.Tests;

public sealed class TerminalRestoreTests
{
    [Fact]
    public void The_sequence_turns_off_every_mode_the_TUI_turned_on()
    {
        var sequence = TerminalRestore.Sequence;

        Assert.Contains("\e[?1003l", sequence);
        Assert.Contains("\e[?1006l", sequence);
        Assert.Contains("\e[?2004l", sequence);
        Assert.Contains("\e[?1049l", sequence);
        Assert.EndsWith("\e[?25h", sequence);
    }

    [Fact]
    public void Kitty_keyboard_flags_are_popped_before_leaving_the_alternate_screen()
    {
        var sequence = TerminalRestore.Sequence;

        Assert.True(sequence.IndexOf("\e[<u", StringComparison.Ordinal) < sequence.IndexOf("\e[?1049l", StringComparison.Ordinal));
    }

    [Fact]
    public void Write_sends_the_sequence_as_is()
    {
        using var output = new MemoryStream();

        TerminalRestore.Write(output);

        Assert.Equal(TerminalRestore.Sequence, Encoding.ASCII.GetString(output.ToArray()));
    }

    [Fact]
    public void Write_to_a_terminal_that_is_gone_does_not_throw()
    {
        TerminalRestore.Write(new BrokenStream());
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("closed");
    }
}
