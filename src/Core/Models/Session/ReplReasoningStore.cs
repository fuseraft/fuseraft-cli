using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace fuseraft.Core.Models.Session;

/// <summary>One assistant message's reasoning, as <see cref="ReplReasoningStore"/> keeps it.</summary>
public sealed record ReplReasoningEntry
{
    [JsonPropertyName("anchor")]   public string  Anchor   { get; init; } = "";
    [JsonPropertyName("model")]    public string? Model    { get; init; }
    [JsonPropertyName("at")]       public DateTimeOffset At { get; init; }
    [JsonPropertyName("text")]     public string? Text     { get; init; }
    [JsonPropertyName("redacted")] public bool    Redacted { get; init; }
}

/// <summary>
/// The model's reasoning for a REPL chat, kept beside its snapshot so a transcript can show it after the process ends.
/// It is for reading back only: it never goes into the history sent to the model, so resume and the prompt cache
/// don't change, and a thinking block is never resent without the signature its provider requires.
/// </summary>
public static partial class ReplReasoningStore
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdPattern();

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    // Anchors already written, per file, so a snapshot saved every turn doesn't reread the whole file each time.
    private static readonly ConcurrentDictionary<string, HashSet<string>> Written = new();

    public static string Root => Path.Combine(FuseraftPaths.GlobalReplSessions, "reasoning");

    /// <summary>Where the reasoning of chat <paramref name="sessionId"/> is kept.</summary>
    public static string PathFor(string sessionId) => Path.Combine(Root, $"repl-{sessionId}.jsonl");

    /// <summary>
    /// What ties an assistant message to its reasoning across compaction and resume: its first tool call's id, or a hash
    /// of its text. Null for a message with neither.
    /// </summary>
    public static string? AnchorOf(ChatMessage message)
    {
        if (message.Contents.OfType<FunctionCallContent>().FirstOrDefault() is { CallId: { Length: > 0 } callId })
            return "call:" + callId;
        var text = message.Text?.Trim();
        return string.IsNullOrEmpty(text)
            ? null
            : "text:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24].ToLowerInvariant();
    }

    /// <summary>The reasoning in <paramref name="message"/>, or null when it has none.</summary>
    public static (string? Text, bool Redacted)? ReasoningOf(ChatMessage message)
    {
        var blocks = message.Contents.OfType<TextReasoningContent>().ToList();
        if (blocks.Count == 0) return null;
        var text = string.Concat(blocks.Select(b => b.Text)).Trim();
        if (text.Length > 0) return (text, false);
        return blocks.Any(b => !string.IsNullOrEmpty(b.ProtectedData)) ? (null, true) : null;
    }

    /// <summary>Appends the reasoning of every assistant message in <paramref name="history"/> not yet kept.</summary>
    public static void Record(string sessionId, string? modelId, IEnumerable<ChatMessage> history)
    {
        if (!IdPattern().IsMatch(sessionId)) return;
        var path = PathFor(sessionId);
        try
        {
            var written = Written.AddOrUpdate(path, p => ReadAnchors(p), (p, known) => File.Exists(p) ? known : []);
            var lines = new StringBuilder();
            var now = DateTimeOffset.UtcNow;
            lock (written)
            {
                foreach (var message in history)
                {
                    if (message.Role != ChatRole.Assistant || ReasoningOf(message) is not { } reasoning) continue;
                    if (AnchorOf(message) is not { } anchor || !written.Add(anchor)) continue;
                    var entry = new ReplReasoningEntry
                    {
                        Anchor = anchor, Model = modelId, At = now, Text = reasoning.Text, Redacted = reasoning.Redacted,
                    };
                    lines.Append(JsonSerializer.Serialize(entry, JsonOptions)).Append('\n');
                }
                if (lines.Length == 0) return;
                Directory.CreateDirectory(Root);
                var isNew = !File.Exists(path);
                File.AppendAllText(path, lines.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                if (isNew && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Written.TryRemove(path, out _);
        }
    }

    /// <summary>The kept reasoning of chat <paramref name="sessionId"/>, by anchor; empty when there is none.</summary>
    public static IReadOnlyDictionary<string, ReplReasoningEntry> Load(string sessionId)
    {
        var entries = new Dictionary<string, ReplReasoningEntry>(StringComparer.Ordinal);
        if (!IdPattern().IsMatch(sessionId)) return entries;
        foreach (var entry in ReadEntries(PathFor(sessionId)))
            entries.TryAdd(entry.Anchor, entry);
        return entries;
    }

    /// <summary>Gives chat <paramref name="toSessionId"/> a copy of <paramref name="fromSessionId"/>'s reasoning, for a fork.</summary>
    public static void Copy(string fromSessionId, string toSessionId)
    {
        if (!IdPattern().IsMatch(fromSessionId) || !IdPattern().IsMatch(toSessionId)) return;
        try
        {
            var from = PathFor(fromSessionId);
            if (!File.Exists(from)) return;
            File.Copy(from, PathFor(toSessionId), overwrite: true);
            Written.TryRemove(PathFor(toSessionId), out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Deletes the reasoning of chat <paramref name="sessionId"/>; true when there was a file.</summary>
    public static bool Delete(string sessionId)
    {
        if (!IdPattern().IsMatch(sessionId)) return false;
        var path = PathFor(sessionId);
        Written.TryRemove(path, out _);
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static HashSet<string> ReadAnchors(string path) =>
        new(ReadEntries(path).Select(e => e.Anchor), StringComparer.Ordinal);

    private static IEnumerable<ReplReasoningEntry> ReadEntries(string path)
    {
        if (!File.Exists(path)) yield break;
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            ReplReasoningEntry? entry = null;
            // A line cut short by a crash is skipped, not fatal to the rest.
            try { entry = JsonSerializer.Deserialize<ReplReasoningEntry>(line, JsonOptions); }
            catch (JsonException) { }
            if (entry is { Anchor.Length: > 0 }) yield return entry;
        }
    }
}
