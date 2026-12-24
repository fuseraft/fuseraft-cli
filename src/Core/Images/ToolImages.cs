using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace fuseraft.Core.Images;

/// <summary>
/// Images a tool opened for the model. A tool result reaches providers as text only, so the tool returns text ending in
/// <see cref="Marker"/> and keeps the bytes here; <see cref="WithToolImages"/> then sends each image in a user message
/// right after the results, which every vision-capable provider accepts.
/// </summary>
public static partial class ToolImages
{
    /// <summary>The tool whose results may carry images; no other result is read for markers.</summary>
    public const string ToolName = "inspect_file";

    /// <summary>Every tool whose results may carry images.</summary>
    public static readonly IReadOnlySet<string> ToolNames = new HashSet<string>(StringComparer.Ordinal) { ToolName, "browser_screenshot" };

    /// <summary>Largest image sent: providers reject far smaller images than <see cref="ImageAttachments.MaxImageBytes"/> (Anthropic: 5 MB).</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    private const int CacheSize = 32;

    private static readonly ConcurrentDictionary<string, DataContent> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentQueue<string> Order = new();

    /// <summary>Keeps <paramref name="image"/> and returns the line that refers to it.</summary>
    public static string Remember(DataContent image)
    {
        var id = Convert.ToHexStringLower(SHA256.HashData(image.Data.Span));
        if (Cache.TryAdd(id, image))
        {
            Order.Enqueue(id);
            while (Cache.Count > CacheSize && Order.TryDequeue(out var old)) Cache.TryRemove(old, out _);
        }
        return Marker(id);
    }

    public static string Marker(string id) => $"[image attached: {id}]";

    [GeneratedRegex(@"\[image attached: ([0-9a-f]{64})\]")]
    private static partial Regex MarkerPattern();

    /// <summary>
    /// <paramref name="messages"/> with each image an <see cref="ToolName"/> result names sent in a user message after
    /// that round's results. Only the <see cref="ImageAttachments.KeepRecentImages"/> most recent are sent; older ones,
    /// ones no longer cached, and all of them when <paramref name="imagesAllowed"/> is false become a short note.
    /// </summary>
    public static IEnumerable<ChatMessage> WithToolImages(IEnumerable<ChatMessage> messages, bool imagesAllowed = true)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        Dictionary<string, string>? toolOf = null;
        var found = new List<(int Index, string Id)>();
        for (var i = 0; i < list.Count; i++)
            foreach (var content in list[i].Contents)
            {
                if (content is FunctionCallContent call)
                    (toolOf ??= new(StringComparer.Ordinal))[call.CallId] = call.Name;
                else if (content is FunctionResultContent result && ResultText(result) is { } text
                         && toolOf is not null && toolOf.TryGetValue(result.CallId, out var name) && ToolNames.Contains(name))
                    foreach (Match m in MarkerPattern().Matches(text))
                        found.Add((i, m.Groups[1].Value));
            }
        if (found.Count == 0) return list;

        var recent = found.Skip(Math.Max(0, found.Count - ImageAttachments.KeepRecentImages)).ToHashSet();
        var output = new List<ChatMessage>(list.Count + found.Count);
        var pending = new List<AIContent>();
        var next = 0;
        for (var i = 0; i < list.Count; i++)
        {
            output.Add(list[i]);
            for (; next < found.Count && found[next].Index == i; next++)
                pending.AddRange(Contents(found[next], recent.Contains(found[next]), imagesAllowed));
            // A round's results can span several messages; the images go after the last of them.
            var resultsContinue = i + 1 < list.Count && list[i + 1].Contents.Any(c => c is FunctionResultContent);
            if (pending.Count > 0 && !resultsContinue)
            {
                output.Add(new ChatMessage(ChatRole.User, [.. pending]));
                pending = [];
            }
        }
        return output;
    }

    /// <summary>Whether <paramref name="messages"/> would carry an image once <see cref="WithToolImages"/> ran.</summary>
    public static bool AnySent(IEnumerable<ChatMessage> messages) => messages.Any(IsCaptioned);

    /// <summary><paramref name="messages"/> with every image <see cref="WithToolImages"/> added swapped for the note a model that takes no images gets.</summary>
    public static IReadOnlyList<ChatMessage> Unsent(IEnumerable<ChatMessage> messages) =>
        [.. messages.Select(m => IsCaptioned(m)
            ? new ChatMessage(ChatRole.User, [.. m.Contents.Where(c => !ImageAttachments.IsImage(c) && !IsCaption(c)).Prepend(NotAllowedNote())])
            : m)];

    private static bool IsCaptioned(ChatMessage m) =>
        m.Role == ChatRole.User && m.Contents.Any(IsCaption) && m.Contents.Any(ImageAttachments.IsImage);

    private static bool IsCaption(AIContent c) => c is TextContent t && t.Text.StartsWith(Caption, StringComparison.Ordinal);

    private static TextContent NotAllowedNote() =>
        new("[The image inspect_file opened isn't shown: this model doesn't accept images.]");

    private static string? ResultText(FunctionResultContent result) => result.Result switch
    {
        string s => s,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e => e.GetString(),
        _ => null,
    };

    private const string Caption = "Image from inspect_file";

    private static IEnumerable<AIContent> Contents((int Index, string Id) found, bool recent, bool imagesAllowed)
    {
        if (!imagesAllowed)
            return [NotAllowedNote()];
        if (!recent)
            return [new TextContent($"[An older image from inspect_file is no longer shown; only the {ImageAttachments.KeepRecentImages} most recent are. Call inspect_file again to look at it.]")];
        if (!Cache.TryGetValue(found.Id, out var image))
            return [new TextContent("[The image inspect_file opened is no longer available. Call inspect_file again to look at it.]")];
        return [new TextContent($"{Caption} ({ImageAttachments.Describe(image)}):"), image];
    }
}
