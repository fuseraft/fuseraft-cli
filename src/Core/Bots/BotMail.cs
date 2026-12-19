using System.Text.Json;

namespace fuseraft.Core.Bots;

/// <summary>A message one bot of a crew sent another (or a person sent a bot) with <c>crew_send</c> or <c>bot send</c>.</summary>
public sealed record BotMessage(string Id, string From, DateTimeOffset SentAt, string Text);

/// <summary>
/// A bot's mailbox: one JSON file per message in its <c>mail/</c> folder, moved to <c>mail/read/</c>
/// once a wake has handed it to the bot. Files, not a queue, so any process can deliver one.
/// </summary>
public static class BotMail
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public const int MaxMessageChars = 8_000;

    private static long _sequence;

    public static BotMessage Send(BotStore to, string from, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("The message is empty.");
        if (text.Length > MaxMessageChars)
            throw new ArgumentException($"The message is {text.Length:N0} characters; the limit is {MaxMessageChars:N0}. Put the details in a file and send its path.");

        Directory.CreateDirectory(to.MailDir);
        var now     = DateTimeOffset.UtcNow;
        var message = new BotMessage(Guid.NewGuid().ToString("N")[..8], from, now, text.Trim());
        // Ticks and a per-process sequence keep messages sent in the same instant in the order they were sent.
        var name    = $"{now.UtcTicks:D19}-{Interlocked.Increment(ref _sequence):D6}-{message.Id}.json";
        var tmp     = Path.Combine(to.MailDir, name + ".tmp");
        File.WriteAllText(tmp, JsonSerializer.Serialize(message, Json));
        File.Move(tmp, Path.Combine(to.MailDir, name));
        return message;
    }

    /// <summary>Unread messages, oldest first.</summary>
    public static IReadOnlyList<(string Path, BotMessage Message)> Unread(BotStore store)
    {
        if (!Directory.Exists(store.MailDir)) return [];
        var result = new List<(string, BotMessage)>();
        foreach (var file in Directory.EnumerateFiles(store.MailDir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                if (JsonSerializer.Deserialize<BotMessage>(File.ReadAllText(file), Json) is { } m) result.Add((file, m));
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }
        return result;
    }

    /// <summary>Files the delivered messages under <c>mail/read/</c>.</summary>
    public static void MarkRead(BotStore store, IEnumerable<string> paths)
    {
        var read = Path.Combine(store.MailDir, "read");
        Directory.CreateDirectory(read);
        foreach (var path in paths)
        {
            try { File.Move(path, Path.Combine(read, Path.GetFileName(path)), overwrite: true); }
            catch (IOException) { }
        }
    }
}
