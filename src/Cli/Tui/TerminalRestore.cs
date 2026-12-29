using System.Runtime.InteropServices;
using System.Text;
using Terminal.Gui.Drivers;

namespace fuseraft.Cli.Tui;

/// <summary>Puts the terminal back the way the TUI found it when the process is killed with SIGTERM.</summary>
/// <remarks>
/// Terminal.Gui restores the termios settings on ProcessExit, but the modes it switched on with escape sequences only when
/// its driver is disposed, which a SIGTERM skips: the shell is left in the alternate screen with every mouse move typed
/// at its prompt. This writes the same sequences its disposal does, then lets the process end as it would have.
/// </remarks>
internal static class TerminalRestore
{
    /// <summary>
    /// What Terminal.Gui writes when it shuts down a full-screen app. The kitty keyboard flags come off first: each screen
    /// keeps its own stack of them, so they're popped from the alternate screen, before leaving it.
    /// </summary>
    public static readonly string Sequence =
        EscSeqUtils.CSI_DisableKittyKeyboardFlags
        + EscSeqUtils.CSI_DisableBracketedPaste
        + EscSeqUtils.CSI_DisableMouseEvents
        + EscSeqUtils.CSI_ResetAttributes
        + EscSeqUtils.CSI_RestoreCursorAndRestoreAltBufferWithBackscroll
        + EscSeqUtils.CSI_ShowCursor;

    /// <summary>Restores the terminal on SIGTERM until disposed; the signal still ends the process.</summary>
    public static IDisposable OnTerminate(Stream? output = null) =>
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Write(output ?? Console.OpenStandardOutput()));

    // Straight to the descriptor, not through Console.Out, whose lock a stuck UI thread may be holding.
    internal static void Write(Stream output)
    {
        try
        {
            output.Write(Encoding.ASCII.GetBytes(Sequence));
            output.Flush();
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Saves the Windows console's input and output modes and puts them back when disposed. Terminal.Gui leaves output
    /// without newline auto-return, so what's printed after it closes would step right on every line; nothing elsewhere.
    /// </summary>
    public static IDisposable ConsoleModes()
    {
        if (!OperatingSystem.IsWindows())
            return new Saved([]);
        List<(nint Handle, uint Mode)> saved = [];
        foreach (var std in new[] { StdInput, StdOutput, StdError })
            if (GetStdHandle(std) is var handle and not 0 and not -1 && GetConsoleMode(handle, out var mode))
                saved.Add((handle, mode));
        return new Saved(saved);
    }

    sealed class Saved(List<(nint Handle, uint Mode)> modes) : IDisposable
    {
        public void Dispose()
        {
            foreach (var (handle, mode) in modes)
                SetConsoleMode(handle, mode);
        }
    }

    const int StdInput = -10, StdOutput = -11, StdError = -12;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint GetStdHandle(int std);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetConsoleMode(nint handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleMode(nint handle, uint mode);
}
