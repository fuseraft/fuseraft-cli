using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using fuseraft.Core.Images;
using fuseraft.Infrastructure.Util;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// What <c>inspect_file</c> says about a file, by what its bytes are (never its extension alone): an image is described
/// and kept for the model to see, a document's text is extracted (with a scanned PDF's pages and an email's photos kept
/// as images), an archive's entries are listed, and anything else gets its type, size and hash. Reads only; the one
/// program it may run is a HEIC converter the machine already has (<see cref="HeicConverter"/>), on a copy.
/// </summary>
internal static class FileInspector
{
    internal const int MaxDocumentChars = 20_000;
    internal const int MaxArchiveEntries = 200;

    /// <summary>Most image bytes one call sends, however many pages or photos it shows.</summary>
    internal const int MaxImageBytesPerCall = 12 * 1024 * 1024;

    /// <summary>
    /// The description of <paramref name="path"/> and the images it shows: the image itself, a scanned PDF's pages (those
    /// <paramref name="pages"/> names, or the scanned ones), or the photos attached to an email.
    /// </summary>
    internal static (string Text, IReadOnlyList<DataContent> Images) Inspect(string path, string? pages = null)
    {
        var info = new FileInfo(path);
        var name = Path.GetFileName(path);
        var head = ReadHead(path, 512);
        var size = FormatSize(info.Length);

        if (ImageAttachments.SniffMediaType(head) is { } mediaType)
            return InspectImage(path, name, mediaType, head, info.Length, size);

        if (HeicConverter.IsHeic(head))
            return InspectHeic(path, name, size);

        if (IsDocument(path, head))
            return InspectDocument(path, name, size, head, pages);

        if (ArchiveKind(head) is { } kind)
            return (InspectArchive(path, name, kind, size), []);

        if (!BinaryFileSniffer.LooksBinary(path))
            return ($"{name}: text, {size}. Use read_file to read it.", []);

        var type = KnownType(head) ?? "binary data of a type inspect_file doesn't recognize";
        return ($"{name}: {type}, {size}.\nSHA-256: {Sha256(path)}\ninspect_file can't interpret it further.", []);
    }

    private static (string, IReadOnlyList<DataContent>) InspectImage(string path, string name, string mediaType, byte[] head, long length, string size)
    {
        var dims = ImageSize(head, path) is { } d ? $", {d.Width}×{d.Height}" : "";
        var described = $"{name}: {mediaType[6..].ToUpperInvariant()} image{dims}, {size}.";
        if (length > ToolImages.MaxBytes)
            return ($"{described} Too large to show you: providers accept images up to about {ToolImages.MaxBytes / 1024 / 1024} MB.", []);

        if (!ImageAttachments.TryCreate(File.ReadAllBytes(path), name, out var image, out var error))
            return ($"{described} It can't be shown: {error}.", []);
        return ($"{described} The image is attached below for you to look at.\n{ToolImages.Remember(image!)}", [image!]);
    }

    private static (string, IReadOnlyList<DataContent>) InspectHeic(string path, string name, string size)
    {
        var described = $"{name}: a HEIC photo (the iPhone's format), {size}.";
        var (jpeg, problem) = HeicConverter.ToJpeg(path);
        if (jpeg is null) return ($"{described} It can't be shown: {problem}", []);
        if (jpeg.Length > ToolImages.MaxBytes || !ImageAttachments.TryCreate(jpeg, Path.ChangeExtension(name, ".jpg"), out var image, out _))
            return ($"{described} Converted, it's still too large to show you.", []);
        string dims;
        try { var (_, w, h) = OfficeDocumentWriter.ImageInfo(jpeg, name); dims = $" ({w}×{h})"; }
        catch (ArgumentException) { dims = ""; }
        return ($"{described} Converted to JPEG{dims} and attached below for you to look at.\n{ToolImages.Remember(image!)}", [image!]);
    }

    private static bool IsDocument(string path, byte[] head) =>
        (DocumentTextExtractor.IsSupported(path)
         && (StartsWith(head, "%PDF-"u8) || StartsWith(head, [0x50, 0x4B, 0x03, 0x04]) || StartsWith(head, [0xD0, 0xCF, 0x11, 0xE0])))
        || (DocumentTextExtractor.TextFormatExtensions.Contains(Path.GetExtension(path)) && !BinaryFileSniffer.LooksBinary(path));

    private static (string, IReadOnlyList<DataContent>) InspectDocument(string path, string name, string size, byte[] head, string? pages)
    {
        string text;
        try
        {
            var (extracted, info) = DocumentTextExtractor.Extract(path);
            var cut = extracted.Length > MaxDocumentChars;
            text = string.IsNullOrWhiteSpace(extracted)
                ? $"{name}: {info}, {size}. It has no text to extract."
                : $"{name}: {info}, {size}.\n\n{(cut ? extracted[..MaxDocumentChars] : extracted)}" +
                  (cut ? $"\n\n[Text cut at {MaxDocumentChars:N0} of {extracted.Length:N0} characters.]" : "");
        }
        catch (Exception ex)
        {
            return ($"{name}: a document ({Path.GetExtension(path)}), {size}, whose text couldn't be extracted: {ex.Message}", []);
        }

        var shown = new ShownImages();
        try
        {
            if (StartsWith(head, "%PDF-"u8)) PdfPages(path, pages, shown);
            else if (EmailReader.IsEmail(path)) EmailPhotos(path, shown);
        }
        catch (FormatException ex)
        {
            shown.Notes.Add($"No pages shown: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            shown.Notes.Add($"Its pictures couldn't be read: {ex.Message}");
        }
        if (shown.Notes.Count == 0 && shown.Images.Count == 0) return (text, []);
        return ($"{text}\n\n{string.Join("\n", shown.Notes)}", shown.Images);
    }

    private sealed class ShownImages
    {
        public List<DataContent> Images { get; } = [];
        public List<string> Notes { get; } = [];
        private long _bytes;

        public void Add(byte[] bytes, string name, string label)
        {
            if (bytes.Length > ToolImages.MaxBytes) { Notes.Add($"{label} is too large to show you."); return; }
            if (_bytes + bytes.Length > MaxImageBytesPerCall) { Notes.Add($"{label} isn't shown: this call has sent as many image bytes as it can. Ask for it on its own."); return; }
            if (!ImageAttachments.TryCreate(bytes, name, out var image, out var error)) { Notes.Add($"{label} can't be shown: {error}."); return; }
            _bytes += bytes.Length;
            Images.Add(image!);
            Notes.Add($"{label}, attached below for you to look at:\n{ToolImages.Remember(image!)}");
        }
    }

    private static void PdfPages(string path, string? spec, ShownImages shown)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        var scanned = Enumerable.Range(1, pdf.NumberOfPages).Any(n => PdfPageImages.IsScanned(pdf.GetPage(n)));
        if (!scanned && string.IsNullOrWhiteSpace(spec)) return;

        var chosen = PdfPageImages.Choose(pdf, spec);
        foreach (var number in chosen)
        {
            var (bytes, problem) = PdfPageImages.PageImage(pdf.GetPage(number));
            if (bytes is null) shown.Notes.Add($"Page {number} can't be shown: {problem}.");
            else shown.Add(bytes, $"page-{number}{(bytes[0] == 0xFF ? ".jpg" : ".png")}", $"Page {number}");
        }
        var rest = pdf.NumberOfPages - chosen.Count;
        if (rest > 0 && chosen.Count > 0)
            shown.Notes.Add($"[Showing page(s) {PdfPageImages.Ranges(chosen)} of {pdf.NumberOfPages}. Give inspect_file pages, like \"{chosen[^1] + 1}-{Math.Min(pdf.NumberOfPages, chosen[^1] + PdfPageImages.MaxPages)}\", to see others; at most {PdfPageImages.MaxPages} at a time.]");
    }

    // An email's photos, and the pages of a scanned PDF attached to it, up to the number of images one call shows.
    private static void EmailPhotos(string path, ShownImages shown)
    {
        var skipped = 0;
        foreach (var attachment in EmailReader.Read(path).Attachments)
        {
            if (EmailReader.ImageKind(attachment.Data) is not null)
            {
                if (shown.Images.Count >= PdfPageImages.MaxPages) { skipped++; continue; }
                var (bytes, name) = (attachment.Data, attachment.Name);
                if (HeicConverter.IsHeic(bytes))
                {
                    var (jpeg, problem) = HeicConverter.ToJpeg(bytes);
                    if (jpeg is null) { shown.Notes.Add($"Attachment {attachment.Name} is a HEIC photo that can't be shown: {problem}"); continue; }
                    (bytes, name) = (jpeg, Path.ChangeExtension(attachment.Name, ".jpg"));
                }
                shown.Add(bytes, name, $"Attachment {attachment.Name}");
            }
            else if (attachment.Data.AsSpan().StartsWith("%PDF-"u8))
            {
                skipped += ScannedAttachmentPages(attachment, shown);
            }
        }
        if (skipped > 0)
            shown.Notes.Add($"[{skipped} more picture(s) attached to the email aren't shown: at most {PdfPageImages.MaxPages} at a time. Ask for the rest once you've read these.]");
    }

    private static int ScannedAttachmentPages(EmailAttachment attachment, ShownImages shown)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(attachment.Data);
        var skipped = 0;
        for (var n = 1; n <= pdf.NumberOfPages; n++)
        {
            var page = pdf.GetPage(n);
            if (!PdfPageImages.IsScanned(page)) continue;
            if (shown.Images.Count >= PdfPageImages.MaxPages) { skipped++; continue; }
            var (bytes, problem) = PdfPageImages.PageImage(page);
            var label = $"Attachment {attachment.Name}, page {n}";
            if (bytes is null) shown.Notes.Add($"{label} can't be shown: {problem}.");
            else shown.Add(bytes, $"page-{n}{(bytes[0] == 0xFF ? ".jpg" : ".png")}", label);
        }
        return skipped;
    }

    private enum Archive { Zip, Tar, GzipTar, Gzip }

    private static Archive? ArchiveKind(byte[] head)
    {
        if (StartsWith(head, [0x50, 0x4B, 0x03, 0x04]) || StartsWith(head, [0x50, 0x4B, 0x05, 0x06])) return Archive.Zip;
        if (head.Length >= 262 && head.AsSpan(257, 5).SequenceEqual("ustar"u8)) return Archive.Tar;
        if (StartsWith(head, [0x1F, 0x8B])) return Archive.Gzip;
        return null;
    }

    private static string InspectArchive(string path, string name, Archive kind, string size)
    {
        var entries = new List<string>();
        var total = 0;
        void Add(string entry, long length)
        {
            total++;
            if (entries.Count < MaxArchiveEntries) entries.Add(entry.EndsWith('/') ? entry : $"{entry} ({FormatSize(length)})");
        }

        try
        {
            switch (kind)
            {
                case Archive.Zip:
                    using (var zip = ZipFile.OpenRead(path))
                        foreach (var e in zip.Entries) Add(e.FullName, e.Length);
                    break;
                case Archive.Tar:
                    using (var stream = File.OpenRead(path)) ReadTar(stream, Add);
                    break;
                case Archive.Gzip:
                    using (var stream = File.OpenRead(path))
                    using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
                    using (var buffered = new BufferedStream(gzip))
                    {
                        var inner = new byte[512];
                        var read = buffered.ReadAtLeast(inner, inner.Length, throwOnEndOfStream: false);
                        if (read < 262 || !inner.AsSpan(257, 5).SequenceEqual("ustar"u8))
                            return $"{name}: gzip-compressed data, {size}. It isn't a tar archive, so there are no entries to list.";
                    }
                    kind = Archive.GzipTar;
                    using (var stream = File.OpenRead(path))
                    using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
                        ReadTar(gzip, Add);
                    break;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException)
        {
            return $"{name}: an archive ({Label(kind)}), {size}, that couldn't be read: {ex.Message}";
        }

        var sb = new StringBuilder($"{name}: {Label(kind)} archive, {size}, {total:N0} entr{(total == 1 ? "y" : "ies")}.");
        foreach (var e in entries) sb.Append("\n  ").Append(e);
        if (total > entries.Count) sb.Append($"\n  … and {total - entries.Count:N0} more.");
        return sb.ToString();

        static void ReadTar(Stream stream, Action<string, long> add)
        {
            using var reader = new TarReader(stream);
            while (reader.GetNextEntry() is { } entry)
                add(entry.EntryType == TarEntryType.Directory && !entry.Name.EndsWith('/') ? entry.Name + "/" : entry.Name, entry.Length);
        }

        static string Label(Archive kind) => kind switch
        {
            Archive.Zip     => "zip",
            Archive.Tar     => "tar",
            Archive.GzipTar => "gzip-compressed tar",
            _               => "gzip",
        };
    }

    private static readonly (byte[] Magic, int Offset, string Type)[] KnownTypes =
    [
        ("\u007fELF"u8.ToArray(), 0, "ELF executable or library"),
        ("MZ"u8.ToArray(), 0, "Windows executable or DLL (PE)"),
        ([0xCF, 0xFA, 0xED, 0xFE], 0, "Mach-O executable"),
        ([0xCA, 0xFE, 0xBA, 0xBE], 0, "Java class file or Mach-O universal binary"),
        ("\0asm"u8.ToArray(), 0, "WebAssembly module"),
        ("SQLite format 3\0"u8.ToArray(), 0, "SQLite database"),
        ("ID3"u8.ToArray(), 0, "MP3 audio"),
        ("OggS"u8.ToArray(), 0, "Ogg audio or video"),
        ("fLaC"u8.ToArray(), 0, "FLAC audio"),
        ("ftyp"u8.ToArray(), 4, "MP4/QuickTime video or audio"),
        ([0x1A, 0x45, 0xDF, 0xA3], 0, "Matroska/WebM video"),
        ([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C], 0, "7-Zip archive"),
        ("Rar!"u8.ToArray(), 0, "RAR archive"),
        ([0x28, 0xB5, 0x2F, 0xFD], 0, "Zstandard-compressed data"),
        ("BZh"u8.ToArray(), 0, "bzip2-compressed data"),
        ([0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00], 0, "xz-compressed data"),
        ("%PDF-"u8.ToArray(), 0, "PDF document"),
    ];

    private static string? KnownType(byte[] head)
    {
        if (head.Length >= 12 && head.AsSpan(0, 4).SequenceEqual("RIFF"u8))
            return head.AsSpan(8, 4).SequenceEqual("WAVE"u8) ? "WAV audio" : head.AsSpan(8, 4).SequenceEqual("AVI "u8) ? "AVI video" : null;
        foreach (var (magic, offset, type) in KnownTypes)
            if (head.Length >= offset + magic.Length && head.AsSpan(offset, magic.Length).SequenceEqual(magic))
                return type;
        return null;
    }

    /// <summary>Width and height from the image's header, without decoding it.</summary>
    internal static (int Width, int Height)? ImageSize(byte[] head, string path)
    {
        var b = head.AsSpan();
        if (b.Length >= 24 && StartsWith(head, [0x89, 0x50, 0x4E, 0x47]))
            return (BinaryPrimitives.ReadInt32BigEndian(b[16..]), BinaryPrimitives.ReadInt32BigEndian(b[20..]));
        if (b.Length >= 10 && StartsWith(head, "GIF8"u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));
        if (b.Length >= 30 && StartsWith(head, "RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8))
        {
            var chunk = b[12..16];
            if (chunk.SequenceEqual("VP8X"u8))
                return (1 + (b[24] | b[25] << 8 | b[26] << 16), 1 + (b[27] | b[28] << 8 | b[29] << 16));
            if (chunk.SequenceEqual("VP8 "u8))
                return (BinaryPrimitives.ReadUInt16LittleEndian(b[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(b[28..]) & 0x3FFF);
            if (chunk.SequenceEqual("VP8L"u8))
            {
                var bits = BinaryPrimitives.ReadUInt32LittleEndian(b[21..]);
                return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
            }
            return null;
        }
        return StartsWith(head, [0xFF, 0xD8]) ? JpegSize(path) : null;
    }

    // The frame header (an SOFn marker) can come after any amount of metadata, so the markers are walked to it.
    private static (int, int)? JpegSize(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            s.Position = 2;
            Span<byte> seg = stackalloc byte[7];
            while (true)
            {
                int marker;
                do { marker = s.ReadByte(); } while (marker == 0xFF);
                if (marker < 0) return null;
                if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) continue;
                if (s.Read(seg[..2]) < 2) return null;
                var length = BinaryPrimitives.ReadUInt16BigEndian(seg);
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                {
                    if (s.Read(seg[..5]) < 5) return null;
                    return (BinaryPrimitives.ReadUInt16BigEndian(seg[3..]), BinaryPrimitives.ReadUInt16BigEndian(seg[1..]));
                }
                if (length < 2) return null;
                s.Position += length - 2;
                if (s.ReadByte() != 0xFF) return null;
            }
        }
        catch (IOException) { return null; }
    }

    private static byte[] ReadHead(string path, int count)
    {
        using var s = File.OpenRead(path);
        var buffer = new byte[(int)Math.Min(count, s.Length)];
        s.ReadExactly(buffer);
        return buffer;
    }

    private static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    private static bool StartsWith(byte[] head, ReadOnlySpan<byte> prefix) =>
        head.Length >= prefix.Length && head.AsSpan(0, prefix.Length).SequenceEqual(prefix);

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024        => $"{bytes:N0} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _             => $"{bytes / 1024.0 / 1024.0:0.#} MB",
    };
}
