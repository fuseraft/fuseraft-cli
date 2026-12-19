using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace fuseraft.Infrastructure.Util;

/// <summary>
/// The pictures on a PDF's pages, so a scanned page (a picture of text, with no text of its own) can be shown to a model
/// that reads images. A page isn't rendered: its largest embedded image is taken as it is.
/// </summary>
public static class PdfPageImages
{
    /// <summary>Most pages shown in one call: the number of images a conversation keeps in view.</summary>
    public const int MaxPages = Core.Images.ImageAttachments.KeepRecentImages;

    /// <summary>Whether <paramref name="page"/> has a picture and next to no text, as a scanner makes it.</summary>
    public static bool IsScanned(Page page) => page.Letters.Count < 10 && page.GetImages().Any();

    /// <summary>The image a page is mostly made of, as PNG or JPEG bytes, or why there's none.</summary>
    public static (byte[]? Bytes, string? Problem) PageImage(Page page)
    {
        var image = page.GetImages().Where(i => !i.IsImageMask).MaxBy(i => (long)i.WidthInSamples * i.HeightInSamples);
        if (image is null) return (null, "it has no picture");

        var raw = image.RawMemory.Span;
        if (raw.Length > 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF) return (raw.ToArray(), null);
        if (raw.Length > 12 && raw[4] == (byte)'j' && raw[5] == (byte)'P' && raw[6] == (byte)' ')
            return (null, "its picture is JPEG 2000, which model providers don't accept");
        try
        {
            if (image.TryGetPng(out var png) && png is { Length: > 0 }) return (png, null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, $"its picture couldn't be decoded ({ex.Message})");
        }
        return (null, "its picture is in an encoding fuseraft can't decode (JBIG2 or similar)");
    }

    /// <summary>
    /// The page numbers <paramref name="spec"/> names ("3", "2-5", "1,4"), within the document; with no spec, the scanned
    /// pages, or the first pages when none are. At most <see cref="MaxPages"/>.
    /// </summary>
    public static IReadOnlyList<int> Choose(PdfDocument pdf, string? spec)
    {
        var count = pdf.NumberOfPages;
        if (string.IsNullOrWhiteSpace(spec))
        {
            var scanned = Enumerable.Range(1, count).Where(n => IsScanned(pdf.GetPage(n))).Take(MaxPages).ToList();
            return scanned.Count > 0 ? scanned : [.. Enumerable.Range(1, Math.Min(count, MaxPages))];
        }

        var pages = new List<int>();
        foreach (var part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', 2, StringSplitOptions.TrimEntries);
            if (!int.TryParse(bounds[0], out var from)) throw new FormatException($"'{part}' isn't a page or a range like 2-5.");
            var to = from;
            if (bounds.Length == 2 && !int.TryParse(bounds[1], out to)) throw new FormatException($"'{part}' isn't a page or a range like 2-5.");
            for (var n = Math.Max(1, from); n <= Math.Min(to, count) && pages.Count < MaxPages; n++)
                if (!pages.Contains(n)) pages.Add(n);
        }
        return pages;
    }

    /// <summary>Page numbers as ranges: 1-3, 5.</summary>
    public static string Ranges(IReadOnlyList<int> pages)
    {
        var parts = new List<string>();
        for (var i = 0; i < pages.Count; i++)
        {
            var start = pages[i];
            while (i + 1 < pages.Count && pages[i + 1] == pages[i] + 1) i++;
            parts.Add(start == pages[i] ? $"{start}" : $"{start}-{pages[i]}");
        }
        return string.Join(", ", parts);
    }
}
