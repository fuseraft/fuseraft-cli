namespace fuseraft.Infrastructure.Tools;

/// <summary>Lets a tool that caps its own output save all of it, through the store the offload filter sets per call.</summary>
public static class ToolOutputSpill
{
    /// <summary>How many times its visible limit a tool may scan to fill the saved copy.</summary>
    public const int MaxScanMultiplier = 20;
    /// <summary>The most results a tool collects for the saved copy, whatever its visible limit.</summary>
    public const int MaxScanResults = 10_000;

    private static readonly AsyncLocal<ToolResultArtifactStore?> CurrentStore = new();

    internal static ToolResultArtifactStore? Current
    {
        get => CurrentStore.Value;
        set => CurrentStore.Value = value;
    }

    /// <summary>How many results to collect when <paramref name="shown"/> are shown: more only when they can be saved.</summary>
    public static int ScanLimit(int shown) =>
        Current?.CanSave == true && shown > 0 ? Math.Max(shown, Math.Min(shown * MaxScanMultiplier, MaxScanResults)) : shown;

    /// <summary>Saves <paramref name="content"/> and returns the path of its plain-text copy, or null when it can't.</summary>
    public static string? Save(string tool, string hint, string content) => Current?.Save(tool, hint, content)?.TextPath;

    /// <summary>The header note for a capped result: where the rest was saved, or the old advice when it couldn't be.</summary>
    public static string LimitNote(string tool, string hint, int found, int shown, int scanLimit, Func<string> fullText)
    {
        if (found < shown || (found == shown && scanLimit > shown)) return string.Empty;
        if (found > shown && Save(tool, hint, fullText()) is { } path)
            return $" (showing the first {shown} of {found}{(found >= scanLimit ? "+" : "")}; all {found}{(found >= scanLimit ? " collected" : "")} are saved at {path} — read or grep that file rather than searching again)";
        return " (limit reached — increase maxResults to see more)";
    }
}
