using System.Text;
using MimeKit;
using OpenMcdf;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Infrastructure.Util;

/// <summary>One file attached to an email; <see cref="Message"/> is set when the attachment is itself an email.</summary>
public sealed record EmailAttachment(string Name, string ContentType, byte[] Data, EmailMessage? Message = null);

/// <summary>An email's headers, body text and attachments.</summary>
public sealed record EmailMessage(
    string? From, string? To, string? Cc, DateTimeOffset? Date, string? Subject, string Body, IReadOnlyList<EmailAttachment> Attachments);

/// <summary>Reads saved emails: .eml (MIME, from any mail program) and .msg (Outlook).</summary>
public static class EmailReader
{
    internal const int MaxAttachmentChars = 8_000;
    private const long MaxAttachmentBytes = 50L * 1024 * 1024;
    private const int MaxDepth = 3;

    [ThreadStatic] private static int _depth;

    public static bool IsEmail(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".eml" or ".msg";

    /// <summary>The email in <paramref name="path"/>, by its contents: an Outlook file is a compound file, anything else is read as MIME.</summary>
    public static EmailMessage Read(string path)
    {
        Span<byte> head = stackalloc byte[8];
        using (var f = File.OpenRead(path)) head = head[..f.Read(head)];
        return head.SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]) ? ReadMsg(path) : ReadEml(path);
    }

    /// <summary>The email as text, each attachment's text (cut at <see cref="MaxAttachmentChars"/>) after it, and an info line.</summary>
    public static (string Text, string Info) Extract(string path)
    {
        var message = Read(path);
        var sb = new StringBuilder();
        Format(message, sb);
        var kind = Path.GetExtension(path).Equals(".msg", StringComparison.OrdinalIgnoreCase) ? "Outlook email" : "Email";
        return (sb.ToString().Trim(), $"{kind} — {message.Attachments.Count} attachment(s)");
    }

    private static void Format(EmailMessage message, StringBuilder sb)
    {
        void Header(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{name}: {value.Trim()}"); }
        Header("From", message.From);
        Header("To", message.To);
        Header("Cc", message.Cc);
        Header("Date", message.Date?.ToString("yyyy-MM-dd HH:mm zzz", System.Globalization.CultureInfo.InvariantCulture));
        Header("Subject", message.Subject);
        if (message.Attachments.Count > 0)
            Header("Attachments", string.Join(", ", message.Attachments.Select(a => a.Name)));
        sb.AppendLine().AppendLine(RtfText.Tidy(message.Body));

        foreach (var attachment in message.Attachments)
        {
            if (attachment.Message is not null)
            {
                sb.AppendLine().AppendLine($"--- Attachment: {attachment.Name} — an email ---");
                if (_depth >= MaxDepth) { sb.AppendLine("[Not read: emails nested this deep aren't opened.]"); continue; }
                _depth++;
                try { Format(attachment.Message, sb); }
                finally { _depth--; }
                continue;
            }
            sb.AppendLine().AppendLine($"--- Attachment: {attachment.Name} ({FileInspector.FormatSize(attachment.Data.Length)}) ---");
            sb.AppendLine(AttachmentText(attachment));
        }
    }

    private static string AttachmentText(EmailAttachment attachment)
    {
        if (attachment.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || ImageKind(attachment.Data) is not null)
            return "[A picture: inspect_file on the email shows it.]";

        var ext = Path.GetExtension(attachment.Name).ToLowerInvariant();
        if (!DocumentTextExtractor.IsSupported(attachment.Name, includeTextFormats: true))
            return ext is ".txt" or ".md" or ".json" or ".xml" or ".log" || attachment.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                ? Cut(Encoding.UTF8.GetString(attachment.Data))
                : "[No text to show: a file of a type fuseraft doesn't read.]";
        if (_depth >= MaxDepth) return "[Not read: attachments nested this deep aren't opened.]";

        var dir = Path.Combine(Path.GetTempPath(), "fuseraft-attachment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _depth++;
        try
        {
            var file = Path.Combine(dir, "attachment" + ext);
            File.WriteAllBytes(file, attachment.Data);
            var (text, info) = DocumentTextExtractor.Extract(file);
            // A scanned attachment's pages are shown by inspecting the email, not the attachment, which has no path of its own.
            text = string.Join("\n", text.Split('\n').Select(l => l.Contains("inspect_file shows them as pictures") ? "[Scanned pages: inspect_file on the email shows them as pictures.]" : l));
            return string.IsNullOrWhiteSpace(text) ? $"[{info} — no text content found.]" : $"[{info}]\n{Cut(text)}";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"[Its text couldn't be read: {ex.Message}]";
        }
        finally
        {
            _depth--;
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string Cut(string text) =>
        text.Length <= MaxAttachmentChars ? text.Trim() : $"{text[..MaxAttachmentChars].Trim()}\n[Cut at {MaxAttachmentChars:N0} of {text.Length:N0} characters.]";

    internal static string? ImageKind(byte[] data) => Core.Images.ImageAttachments.SniffMediaType(data) ?? (HeicConverter.IsHeic(data) ? "image/heic" : null);

    // MIME (.eml)

    private static EmailMessage ReadEml(string path)
    {
        using var stream = File.OpenRead(path);
        return FromMime(MimeMessage.Load(stream));
    }

    private static EmailMessage FromMime(MimeMessage message)
    {
        var body = message.TextBody;
        if (string.IsNullOrWhiteSpace(body) && message.HtmlBody is { } html) body = HtmlText.Convert(html).Text;

        var attachments = new List<EmailAttachment>();
        long total = 0;
        foreach (var entity in message.BodyParts)
        {
            if (entity is MessagePart nested && nested.Message is not null)
            {
                using var raw = new MemoryStream();
                nested.Message.WriteTo(raw);
                attachments.Add(new(Name(nested.ContentDisposition?.FileName, nested.Message.Subject, ".eml"), "message/rfc822", raw.ToArray(), FromMime(nested.Message)));
                continue;
            }
            if (entity is not MimePart part || part.Content is null) continue;
            var isBody = !part.IsAttachment && part.ContentType.MediaType.Equals("text", StringComparison.OrdinalIgnoreCase);
            if (isBody) continue;

            using var data = new MemoryStream();
            part.Content.DecodeTo(data);
            total += data.Length;
            if (total > MaxAttachmentBytes) break;
            attachments.Add(new(Name(part.FileName, null, Extension(part.ContentType.MimeType)), part.ContentType.MimeType, data.ToArray()));
        }

        return new(message.From?.ToString(), message.To?.ToString(), message.Cc?.Count > 0 ? message.Cc.ToString() : null,
            message.Date == DateTimeOffset.MinValue ? null : message.Date, message.Subject, body ?? string.Empty, attachments);
    }

    private static string Name(string? fileName, string? subject, string extension)
    {
        var name = !string.IsNullOrWhiteSpace(fileName) ? fileName : !string.IsNullOrWhiteSpace(subject) ? subject + extension : "attachment" + extension;
        return Path.GetFileName(name.Replace('\\', '/')).Trim();
    }

    private static string Extension(string mimeType) => mimeType.ToLowerInvariant() switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/heic" or "image/heif" => ".heic",
        "text/plain" => ".txt",
        "text/html" => ".html",
        "text/csv" => ".csv",
        _ => ".bin",
    };

    // Outlook (.msg): a compound file of MAPI properties, as MS-OXMSG lays them out.

    private const int PtString = 0x001F, PtString8 = 0x001E, PtBinary = 0x0102, PtSysTime = 0x0040, PtLong = 0x0003;

    private static EmailMessage ReadMsg(string path)
    {
        using var root = RootStorage.OpenRead(path);
        return FromMsg(root, topLevel: true, depth: 0);
    }

    private static EmailMessage FromMsg(OpenMcdf.Storage storage, bool topLevel, int depth)
    {
        var fixedProps = FixedProperties(storage, topLevel ? 32 : 24);
        var body = String(storage, 0x1000);
        if (string.IsNullOrWhiteSpace(body))
        {
            var html = String(storage, 0x1013) ?? (Binary(storage, 0x1013) is { } h ? Encoding.UTF8.GetString(h) : null);
            if (!string.IsNullOrWhiteSpace(html)) body = HtmlText.Convert(html).Text;
            else if (Binary(storage, 0x1009) is { } compressed)
            {
                try { body = RtfText.Convert(Encoding.Latin1.GetString(RtfText.Decompress(compressed))); }
                catch (InvalidDataException) { }
            }
        }

        var from = String(storage, 0x0C1A);
        var address = String(storage, 0x5D01) ?? String(storage, 0x0C1F);
        if (address is not null && address.Contains('@'))
            from = string.IsNullOrWhiteSpace(from) || from == address ? address : $"{from} <{address}>";

        DateTimeOffset? date = null;
        foreach (var id in (ushort[])[0x0039, 0x0E06])
            if (fixedProps.TryGetValue(((uint)id << 16) | PtSysTime, out var value) && value != 0)
            {
                try { date = DateTimeOffset.FromFileTime(value); break; } catch (ArgumentOutOfRangeException) { }
            }

        var attachments = new List<EmailAttachment>();
        long total = 0;
        foreach (var entry in storage.EnumerateEntries().Where(e => e.Type == EntryType.Storage && e.Name.StartsWith("__attach_version1.0_", StringComparison.Ordinal)).OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            var attach = storage.OpenStorage(entry.Name);
            var name = String(attach, 0x3707) ?? String(attach, 0x3704) ?? String(attach, 0x3001) ?? "attachment";
            var mime = String(attach, 0x370E) ?? "application/octet-stream";
            if (attach.TryOpenStorage(Substg(0x3701, 0x000D), out var embedded) && embedded is not null)
            {
                if (depth < MaxDepth)
                {
                    var nested = FromMsg(embedded, topLevel: false, depth + 1);
                    attachments.Add(new(Name(null, nested.Subject ?? name, ".msg"), "message/rfc822", [], nested));
                }
                continue;
            }
            var data = Binary(attach, 0x3701);
            if (data is null) continue;
            total += data.Length;
            if (total > MaxAttachmentBytes) break;
            attachments.Add(new(Name(name, null, ".bin"), mime, data));
        }

        return new(from, String(storage, 0x0E04), NullIfEmpty(String(storage, 0x0E03)), date, String(storage, 0x0037), body ?? string.Empty, attachments);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string Substg(int id, int type) => $"__substg1.0_{id:X4}{type:X4}";

    private static byte[]? Read(OpenMcdf.Storage storage, string name)
    {
        if (!storage.TryOpenStream(name, out var stream) || stream is null) return null;
        using (stream)
        {
            if (stream.Length > MaxAttachmentBytes) return null;
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    private static byte[]? Binary(OpenMcdf.Storage storage, int id) => Read(storage, Substg(id, PtBinary));

    private static string? String(OpenMcdf.Storage storage, int id)
    {
        if (Read(storage, Substg(id, PtString)) is { } unicode) return Encoding.Unicode.GetString(unicode).TrimEnd('\0');
        if (Read(storage, Substg(id, PtString8)) is { } ansi) return Encoding.Latin1.GetString(ansi).TrimEnd('\0');
        return null;
    }

    // The properties stream holds each fixed-size property as 16 bytes: tag, flags, then the value.
    private static Dictionary<uint, long> FixedProperties(OpenMcdf.Storage storage, int headerSize)
    {
        var result = new Dictionary<uint, long>();
        if (Read(storage, "__properties_version1.0") is not { } bytes) return result;
        for (var i = headerSize; i + 16 <= bytes.Length; i += 16)
        {
            var tag = BitConverter.ToUInt32(bytes, i);
            if ((tag & 0xFFFF) is PtSysTime or PtLong) result[tag] = BitConverter.ToInt64(bytes, i + 8);
        }
        return result;
    }
}
