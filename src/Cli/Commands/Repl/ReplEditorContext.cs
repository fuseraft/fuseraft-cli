using System.Text.RegularExpressions;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// The editor context the VS Code chat panel sends with a message (withContext in fuseraft-vscode's media/repl.js), told
/// apart from what the user wrote: the file open in the editor, files they referenced, and code they selected. Keep in
/// sync with withContext, and with stripContext there and stripMessageContext in its src/editorContext.ts.
/// </summary>
internal static partial class ReplEditorContext
{
    [GeneratedRegex(@"\GThe file open in the user's editor: [^\n]*\n\n")]
    private static partial Regex ActiveFile();

    [GeneratedRegex(@"\GThe user referenced the following files which may be of interest in this message:\n(?:\d+\. [^\n]*\n)+\n")]
    private static partial Regex ReferencedFiles();

    [GeneratedRegex(@"\GThe user selected [^\n]*; it is too long to include here, so read those lines\.\n\n")]
    private static partial Regex LongSelection();

    [GeneratedRegex(@"\GThe user selected this code from [^\n]*:\n(`{3,})[^\n]*\n")]
    private static partial Regex Selection();

    /// <summary>
    /// What the user wrote, and the context blocks sent with it in the order they were sent; no blocks when the message has
    /// none, or when any part of it doesn't read exactly as the panel writes it.
    /// </summary>
    internal static (string Message, IReadOnlyList<string> Context) Split(string text)
    {
        var normalized = text.ReplaceLineEndings("\n");
        // A $skill message keeps the skill first, so the panel puts its context after the message instead.
        if (normalized.StartsWith('$') && normalized.IndexOf(" \n\n", StringComparison.Ordinal) is var gap and >= 0)
        {
            // The last block ends the message rather than a blank line, so one is added for it to end on.
            var tail = normalized[(gap + 3)..] + "\n\n";
            var (after, end) = Blocks(tail);
            if (after.Count > 0 && end == tail.Length)
                return (normalized[..gap], after);
        }
        var (found, at) = Blocks(normalized);
        return found.Count == 0 ? (text, []) : (normalized[at..], found);
    }

    // The context blocks at the start of text, each followed by a blank line, and where they end.
    static (List<string> Found, int End) Blocks(string text)
    {
        var found = new List<string>();
        var at = 0;
        while (Next(text, at) is int end)
        {
            found.Add(text[at..end].TrimEnd('\n'));
            at = end;
        }
        return (found, at);
    }

    // Where the context block starting at at ends, blank line included; null when none starts there.
    static int? Next(string text, int at)
    {
        foreach (var block in new[] { ActiveFile(), ReferencedFiles(), LongSelection() })
            if (block.Match(text, at) is { Success: true } m)
                return m.Index + m.Length;
        if (Selection().Match(text, at) is not { Success: true } selection)
            return null;
        var close = "\n" + selection.Groups[1].Value + "\n\n";
        var end = text.IndexOf(close, selection.Index + selection.Length - 1, StringComparison.Ordinal);
        return end < 0 ? null : end + close.Length;
    }
}
