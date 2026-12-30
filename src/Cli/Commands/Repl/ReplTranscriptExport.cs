using System.Text;
using fuseraft.Cli.Tui;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Mcp;
using Microsoft.Extensions.AI;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// The Markdown <c>/save</c> writes: every message in order, and every tool call with what it was called with and the start
/// of what it returned, so the transcript shows what was done and not only what was said about it.
/// </summary>
internal static class ReplTranscriptExport
{
    /// <summary>How much of a result is shown: its start, which says whether the call did what was meant.</summary>
    internal static readonly Limit ResultLimit = new(Lines: 20, Chars: 2000);

    /// <summary>How much of a call's arguments is shown: all of a command, but not all of a large file being written.</summary>
    internal static readonly Limit ArgumentLimit = new(Lines: 100, Chars: 10_000);

    internal readonly record struct Limit(int Lines, int Chars);

    /// <summary>The transcript of <paramref name="history"/>, without the system prompt, headed by the chat's title when it has one.</summary>
    internal static string Render(IReadOnlyList<ChatMessage> history, string modelId, string sessionId, string cwd, DateTimeOffset saved,
        string? title = null, IReadOnlyDictionary<string, ReplReasoningEntry>? reasoning = null)
    {
        var sb = new StringBuilder();
        var heading = title?.ReplaceLineEndings(" ").Trim();
        sb.AppendLine($"# {(string.IsNullOrEmpty(heading) ? "fuseraft REPL transcript" : heading)}").AppendLine();
        sb.AppendLine($"- **Session:** {sessionId}");
        sb.AppendLine($"- **Model when saved:** {modelId}");
        sb.AppendLine($"- **Directory:** {cwd}");
        sb.AppendLine($"- **Saved:** {saved:yyyy-MM-dd HH:mm:ss zzz}").AppendLine();
        sb.AppendLine($"Each tool call shows the arguments it was called with and what it returned. A result longer than {ResultLimit.Lines} " +
                      $"lines or {ResultLimit.Chars:N0} characters shows its start, and says how much of it that is; so do arguments " +
                      $"over {ArgumentLimit.Lines} lines or {ArgumentLimit.Chars:N0} characters. Messages fuseraft sent to the model " +
                      "on its own are marked as such. The model's reasoning, where it was kept, is quoted before what it led to.");

        var results = new Dictionary<string, FunctionResultContent>();
        foreach (var result in history.SelectMany(m => m.Contents.OfType<FunctionResultContent>()))
            if (result.CallId is { } id)
                results[id] = result;

        string? section = null;
        void Section(string heading)
        {
            if (section == heading)
                return;
            section = heading;
            sb.AppendLine().AppendLine($"## {heading}");
        }

        foreach (var message in history)
        {
            if (message.Role == ChatRole.User)
                User(message);
            else if (message.Role == ChatRole.Assistant)
                Assistant(message);
        }
        return sb.ToString();

        void User(ChatMessage message)
        {
            var text = message.Text ?? "";
            if (ReplCommands.IsCompactedSummary(text))
            {
                Section("Earlier conversation, compacted");
                sb.AppendLine().AppendLine("_The conversation before this point was replaced by this summary, which is all the model kept of it._");
                sb.AppendLine().AppendLine(Quote(ReplCommands.StripCompactedPrefix(text)));
            }
            else if (ReplReplay.IsStepMessage(text) || text.StartsWith(ReplCommands.RunResultPrefix, StringComparison.Ordinal)
                     || ReplTurn.IsInternalCorrectionMessage(text))
            {
                // Its own section every time, so it never reads as part of the reply around it.
                section = null;
                Section("fuseraft, to the model");
                sb.AppendLine().AppendLine(Quote(text));
            }
            else
            {
                section = null;
                Section("You");
                if (ReplSerializedMessage.TypedOf(message) is { } typed)
                {
                    // A $skill turn: what was typed, then the skill's text it was sent as.
                    sb.AppendLine().AppendLine(typed);
                    sb.AppendLine().AppendLine("_Sent as the skill's instructions:_");
                    sb.AppendLine().AppendLine(Quote(text.Trim()));
                    return;
                }
                var (said, context) = ReplEditorContext.Split(text);
                var images = message.Contents.Count(ImageAttachments.IsImage);
                if (said.Trim().Length > 0)
                    sb.AppendLine().AppendLine(said.Trim());
                if (images > 0)
                    sb.AppendLine().AppendLine(ImageAttachments.TranscriptMarker(images));
                if (context.Count > 0)
                {
                    // Labelled rather than dropped: the model read it as part of the message.
                    sb.AppendLine().AppendLine("_Sent with it from the editor:_");
                    sb.AppendLine().AppendLine(Quote(string.Join("\n\n", context)));
                }
            }
        }

        void Assistant(ChatMessage message)
        {
            var text = ReplTurn.SanitizeAssistantResponse(message.Text ?? "", out _).Trim();
            var calls = message.Contents.OfType<FunctionCallContent>().ToList();
            var thought = ReplReasoningStore.ReasoningOf(message)
                          ?? (reasoning is not null && ReplReasoningStore.AnchorOf(message) is { } anchor
                              && reasoning.TryGetValue(anchor, out var kept) ? (kept.Text, kept.Redacted) : null);
            if (text.Length == 0 && calls.Count == 0 && thought is null)
                return;
            Section("Assistant");
            if (thought is { Text: { Length: > 0 } thinking })
                sb.AppendLine().AppendLine("_Reasoning:_").AppendLine().AppendLine(Quote(thinking));
            else if (thought is { Redacted: true })
                sb.AppendLine().AppendLine("_Reasoning: redacted by the provider._");
            if (text.Length > 0)
                sb.AppendLine().AppendLine(text);
            foreach (var call in calls)
                Call(call, call.CallId is { } id ? results.GetValueOrDefault(id) : null);
        }

        void Call(FunctionCallContent call, FunctionResultContent? result)
        {
            var status = result is null ? "· no result: the call didn't finish" : ReplTurn.IsToolFailure(result) ? "· ✗ failed" : "· ✓";
            sb.AppendLine().AppendLine($"**↳ {call.Name}** {status}");
            var arguments = TuiRenderer.FormatArguments(call.Arguments);
            if (arguments.Length > 0)
                Excerpt("Arguments", arguments, ArgumentLimit);
            if (result is not null)
                Excerpt("Result", result.Exception?.Message ?? McpToolResult.Display(result.Result, indentJson: true), ResultLimit);
        }

        void Excerpt(string label, string text, Limit limit)
        {
            text = text.ReplaceLineEndings("\n").TrimEnd();
            if (text.Length == 0)
            {
                sb.AppendLine().AppendLine($"{label}: _(empty)_");
                return;
            }
            var (shown, note) = Cut(text, limit);
            sb.AppendLine().AppendLine(note is null ? $"{label}:" : $"{label} ({note}):");
            var fence = Fence(shown);
            sb.AppendLine().AppendLine(fence).AppendLine(shown).AppendLine(fence);
        }
    }

    /// <summary>Writes <paramref name="markdown"/> to <paramref name="path"/> as UTF-8 without a byte-order mark, which some Markdown tools show or choke on.</summary>
    internal static void Save(string path, string markdown)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// The start of <paramref name="text"/>, and how much of it that is when it isn't all of it. Text only a little over the
    /// limit is shown whole, since cutting it would save a line or two and still leave the reader unsure what was left out.
    /// </summary>
    internal static (string Shown, string? Note) Cut(string text, Limit limit)
    {
        var lines = text.Split('\n');
        var cutLines = lines.Length > limit.Lines + limit.Lines / 4;
        var shown = cutLines ? string.Join('\n', lines[..limit.Lines]) : text;
        if (shown.Length > limit.Chars + limit.Chars / 4)
        {
            var end = char.IsHighSurrogate(shown[limit.Chars - 1]) ? limit.Chars - 1 : limit.Chars;
            return (shown[..end], $"first {end:N0} of {text.Length:N0} characters");
        }
        return cutLines ? (shown, $"first {limit.Lines} of {lines.Length:N0} lines") : (shown, null);
    }

    // Longer than any run of backticks in the text, so nothing in it can close the block early.
    internal static string Fence(string text)
    {
        int longest = 0, run = 0;
        foreach (var c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return new string('`', Math.Max(3, longest + 1));
    }

    static string Quote(string text) =>
        string.Join('\n', text.Trim().ReplaceLineEndings("\n").Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));
}
