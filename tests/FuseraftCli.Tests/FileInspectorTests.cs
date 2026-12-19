using System.Formats.Tar;
using System.IO.Compression;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class FileInspectorTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-inspect-");

    public void Dispose() => _dir.Delete(recursive: true);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir.FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    internal static byte[] Png(int width, int height, int padding = 0)
    {
        byte[] head = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        var dims = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(dims, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(dims.AsSpan(4), height);
        return [.. head, .. dims, 8, 6, 0, 0, 0, .. new byte[4 + padding]];
    }

    [Fact]
    public void An_image_is_described_with_its_pixel_size_and_kept_for_the_model()
    {
        var (text, image) = FileInspector.Inspect(Write("banner.png", Png(1280, 640)));

        Assert.Contains("banner.png: PNG image, 1280×640", text);
        Assert.Contains("attached below", text);
        Assert.Contains("[image attached: ", text);
        Assert.Equal("image/png", Assert.Single(image).MediaType);
    }

    [Fact]
    public void The_bytes_decide_not_the_extension()
    {
        var (text, image) = FileInspector.Inspect(Write("notes.txt", Png(2, 3)));

        Assert.Contains("PNG image, 2×3", text);
        Assert.Single(image);
    }

    [Fact]
    public void An_image_too_large_to_send_is_described_but_not_kept()
    {
        var (text, image) = FileInspector.Inspect(Write("huge.png", Png(9000, 9000, padding: 6 * 1024 * 1024)));

        Assert.Contains("9000×9000", text);
        Assert.Contains("Too large to show you", text);
        Assert.DoesNotContain("[image attached", text);
        Assert.Empty(image);
    }

    [Fact]
    public void Jpeg_gif_and_webp_sizes_come_from_their_headers()
    {
        // JPEG: SOI, an APP0 segment to walk past, then SOF0 with height 480 and width 640.
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x01, 0xE0, 0x02, 0x80, 0x03, .. new byte[16]];
        byte[] gif = [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', 0x10, 0x00, 0x20, 0x00, .. new byte[16]];
        byte[] webp = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P',
                       (byte)'V', (byte)'P', (byte)'8', (byte)'X', 10, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0x03, 0x00, 0xDF, 0x01, 0x00, .. new byte[8]];

        Assert.Contains("JPEG image, 640×480", FileInspector.Inspect(Write("a.jpg", jpeg)).Text);
        Assert.Contains("GIF image, 16×32", FileInspector.Inspect(Write("a.gif", gif)).Text);
        Assert.Contains("WEBP image, 1024×480", FileInspector.Inspect(Write("a.webp", webp)).Text);
    }

    [Fact]
    public void A_zip_lists_its_entries()
    {
        var path = Path.Combine(_dir.FullName, "site.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry("index.html").Open())) w.Write("<html></html>");
            zip.CreateEntry("assets/");
        }

        var text = FileInspector.Inspect(path).Text;

        Assert.Contains("zip archive", text);
        Assert.Contains("2 entries", text);
        Assert.Contains("index.html (13 bytes)", text);
        Assert.Contains("assets/", text);
    }

    [Fact]
    public void A_tar_gz_lists_its_entries_and_a_long_listing_is_cut()
    {
        var src = Directory.CreateDirectory(Path.Combine(_dir.FullName, "src"));
        for (var i = 0; i < FileInspector.MaxArchiveEntries + 5; i++) File.WriteAllText(Path.Combine(src.FullName, $"f{i}.txt"), "x");
        var path = Path.Combine(_dir.FullName, "src.tar.gz");
        using (var file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            TarFile.CreateFromDirectory(src.FullName, gzip, includeBaseDirectory: false);

        var text = FileInspector.Inspect(path).Text;

        Assert.Contains("gzip-compressed tar archive", text);
        Assert.Contains("… and ", text);
    }

    [Fact]
    public void Plain_gzip_data_says_there_are_no_entries()
    {
        var path = Path.Combine(_dir.FullName, "log.gz");
        using (var file = File.Create(path))
        using (var gzip = new GZipStream(file, CompressionLevel.Fastest))
            gzip.Write("just a log line\n"u8);

        Assert.Contains("isn't a tar archive", FileInspector.Inspect(path).Text);
    }

    [Fact]
    public void A_docx_gives_its_text()
    {
        var path = Path.Combine(_dir.FullName, "spec.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            doc.AddMainDocumentPart().Document = new Document(new Body(new Paragraph(new Run(new Text("The banner says hello.")))));
        }

        var text = FileInspector.Inspect(path).Text;

        Assert.Contains("The banner says hello.", text);
        Assert.DoesNotContain("zip archive", text);
    }

    [Fact]
    public void An_executable_gets_its_type_size_and_hash_without_a_byte_dump()
    {
        var text = FileInspector.Inspect(Write("tool", [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, .. new byte[64]])).Text;

        Assert.Contains("ELF executable", text);
        Assert.Matches("SHA-256: [0-9a-f]{64}", text);
        Assert.Contains("can't interpret it further", text);
    }

    [Fact]
    public void Unknown_binary_data_says_so()
    {
        var text = FileInspector.Inspect(Write("blob.bin", [0x01, 0x00, 0x02, 0x00, 0x03])).Text;

        Assert.Contains("doesn't recognize", text);
    }

    [Fact]
    public void A_text_file_points_to_read_file() =>
        Assert.Contains("Use read_file", FileInspector.Inspect(Write("README.md", "# hi\n"u8.ToArray())).Text);

    [Fact]
    public void A_scanned_pdf_shows_its_scanned_pages_as_pictures()
    {
        var (text, images) = FileInspector.Inspect(Write("statement.pdf", PdfPageImagesTests.Pdf("Cover letter", "jpeg", "png")));

        Assert.Contains("3 page(s), 2 scanned without text", text);
        Assert.Contains("Page 2, attached below", text);
        Assert.Contains("Page 3, attached below", text);
        Assert.Equal(2, images.Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(text, @"\[image attached: ").Count);
        Assert.Equal("image/jpeg", images[0].MediaType);
    }

    [Fact]
    public void Pages_picks_which_pdf_pages_are_shown_and_says_how_to_see_more()
    {
        var path = Write("long.pdf", PdfPageImagesTests.Pdf("jpeg", "jpeg", "jpeg", "jpeg", "jpeg", "jpeg"));

        var (first, shown) = FileInspector.Inspect(path);
        var (later, laterShown) = FileInspector.Inspect(path, pages: "6");

        Assert.Equal(4, shown.Count);
        Assert.Contains("Showing page(s) 1-4 of 6. Give inspect_file pages, like \"5-6\"", first);
        Assert.Single(laterShown);
        Assert.Contains("Page 6, attached below", later);
        Assert.Contains("No pages shown: 'x' isn't a page", FileInspector.Inspect(path, pages: "x").Text);
    }

    [Fact]
    public void A_pdf_with_text_shows_no_pictures_unless_pages_are_asked_for()
    {
        var path = Write("report.pdf", PdfPageImagesTests.Pdf("Quarterly report"));

        Assert.Empty(FileInspector.Inspect(path).Images);
        Assert.Contains("Page 1 can't be shown: it has no picture", FileInspector.Inspect(path, pages: "1").Text);
    }

    [Fact]
    public void An_email_shows_its_photos_and_the_pages_of_a_scanned_pdf_attached_to_it()
    {
        var (text, images) = FileInspector.Inspect(Write("fwd.eml", EmailReaderTests.Eml(pdf: PdfPageImagesTests.Pdf("jpeg", "Typed page"))));

        Assert.Contains("Subject: Fwd: receipt", text);
        Assert.Contains("Attachment IMG_2041.jpg, attached below", text);
        Assert.Contains("Attachment invoice.pdf, page 1, attached below", text);
        Assert.Equal(2, images.Count);
    }

    [Fact]
    public void A_csv_rtf_or_html_file_is_read_as_a_document()
    {
        var csv = Write("rows.csv", "a,b\n1,2\n"u8.ToArray());
        var html = Write("page.html", "<html><head><title>Policy</title></head><body><p>Book economy.</p></body></html>"u8.ToArray());

        Assert.Contains("CSV — 2 row(s), 2 column(s)", FileInspector.Inspect(csv).Text);
        Assert.Contains("HTML page — Policy", FileInspector.Inspect(html).Text);
        Assert.Contains("Book economy.", FileInspector.Inspect(html).Text);
    }
}

[Collection(nameof(HeicConverterTests))]
public sealed class FileInspectorHeicTests : IDisposable
{
    private readonly Func<string, string?> _original = fuseraft.Infrastructure.Util.HeicConverter.FindTool;
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-inspect-heic-");

    public void Dispose()
    {
        fuseraft.Infrastructure.Util.HeicConverter.FindTool = _original;
        _dir.Delete(recursive: true);
    }

    [Fact]
    public void A_heic_photo_is_converted_and_shown_when_the_machine_can()
    {
        if (OperatingSystem.IsWindows()) return;
        var jpeg = Path.Combine(_dir.FullName, "out.jpg");
        File.WriteAllBytes(jpeg, PdfPageImagesTests.TinyJpeg);
        var script = Path.Combine(_dir.FullName, "heif-dec");
        File.WriteAllText(script, $"#!/bin/sh\ncp '{jpeg}' \"$4\"\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        fuseraft.Infrastructure.Util.HeicConverter.FindTool = name => name == "heif-dec" ? script : null;
        var photo = Path.Combine(_dir.FullName, "IMG_0001.HEIC");
        File.WriteAllBytes(photo, HeicConverterTests.Heic());

        var (text, images) = FileInspector.Inspect(photo);

        Assert.Contains("IMG_0001.HEIC: a HEIC photo (the iPhone's format)", text);
        Assert.Contains("Converted to JPEG (16×12) and attached below", text);
        Assert.Equal("image/jpeg", Assert.Single(images).MediaType);
    }

    [Fact]
    public void A_heic_photo_that_cannot_be_converted_says_why()
    {
        fuseraft.Infrastructure.Util.HeicConverter.FindTool = _ => null;
        var photo = Path.Combine(_dir.FullName, "IMG_0002.heic");
        File.WriteAllBytes(photo, HeicConverterTests.Heic());

        var (text, images) = FileInspector.Inspect(photo);

        Assert.Contains("It can't be shown: Model providers don't accept HEIC", text);
        Assert.Empty(images);
    }
}
