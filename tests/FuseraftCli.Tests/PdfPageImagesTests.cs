using fuseraft.Infrastructure.Util;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace FuseraftCli.Tests;

public sealed class PdfPageImagesTests
{
    internal static readonly byte[] TinyJpeg = Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAoHBwgHBgoICAgLCgoLDhgQDg0NDh0VFhEYIx8lJCIfIiEmKzcvJik0KSEiMEExNDk7Pj4+JS5ESUM8SDc9Pjv/2wBDAQoLCw4NDhwQEBw7KCIoOzs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozs7Ozv/wAARCAAMABADASIAAhEBAxEB/8QAFgABAQEAAAAAAAAAAAAAAAAAAAUG/8QAGRAAAQUAAAAAAAAAAAAAAAAAAAITFFFh/8QAFQEBAQAAAAAAAAAAAAAAAAAABQb/xAAXEQADAQAAAAAAAAAAAAAAAAAAAxZh/9oADAMBAAIRAxEAPwDFS9EvSO4qw4qyxl0YO0bj/9k=");

    /// <summary>A PDF whose pages are scans (a JPEG and a PNG) or text, as <paramref name="pages"/> lists them.</summary>
    internal static byte[] Pdf(params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var kind in pages)
        {
            var page = builder.AddPage(PageSize.A4);
            var box = new PdfRectangle(0, 0, 595, 842);
            if (kind == "jpeg") page.AddJpeg(TinyJpeg, box);
            else if (kind == "png") page.AddPng(OfficeDocumentWriterTests.TinyPng, box);
            else page.AddText(kind, 12, new PdfPoint(50, 700), font);
        }
        return builder.Build();
    }

    [Fact]
    public void AScannedPage_IsOneWithAPictureAndNoText()
    {
        using var pdf = PdfDocument.Open(Pdf("jpeg", "Quarterly results for the board"));

        Assert.True(PdfPageImages.IsScanned(pdf.GetPage(1)));
        Assert.False(PdfPageImages.IsScanned(pdf.GetPage(2)));
    }

    [Fact]
    public void PageImage_GivesAJpegAsItIs_AndAnythingElseAsPng()
    {
        using var pdf = PdfDocument.Open(Pdf("jpeg", "png", "text only"));

        Assert.Equal(TinyJpeg, PdfPageImages.PageImage(pdf.GetPage(1)).Bytes);
        Assert.Equal(0x89, PdfPageImages.PageImage(pdf.GetPage(2)).Bytes![0]);
        Assert.Equal("it has no picture", PdfPageImages.PageImage(pdf.GetPage(3)).Problem);
    }

    [Fact]
    public void Choose_DefaultsToTheScannedPages_ThenTheFirst_AndReadsRanges()
    {
        using var scanned = PdfDocument.Open(Pdf("text one", "jpeg", "text two", "png"));
        using var text = PdfDocument.Open(Pdf("a", "b", "c", "d", "e", "f"));
        using var long_ = PdfDocument.Open(Pdf("a", "b", "c", "d", "e", "f", "g", "h"));

        Assert.Equal([2, 4], PdfPageImages.Choose(scanned, null));
        Assert.Equal([1, 2, 3, 4], PdfPageImages.Choose(text, null));
        Assert.Equal([3], PdfPageImages.Choose(long_, "3"));
        Assert.Equal([2, 3, 4, 5], PdfPageImages.Choose(long_, "2-8"));
        Assert.Equal([1, 6], PdfPageImages.Choose(long_, "1, 6, 99"));
        Assert.Contains("isn't a page", Assert.Throws<FormatException>(() => PdfPageImages.Choose(long_, "first")).Message);
    }

    [Fact]
    public void Ranges_JoinsRunsOfPages() =>
        Assert.Equal("1-3, 5, 7-8", PdfPageImages.Ranges([1, 2, 3, 5, 7, 8]));

    [Fact]
    public void Extract_SaysWhichPagesAreScans()
    {
        var path = Path.Combine(Path.GetTempPath(), $"scan-{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, Pdf("Cover letter text", "jpeg", "jpeg"));
        try
        {
            var (text, info) = DocumentTextExtractor.Extract(path);
            Assert.Equal("PDF — 3 page(s), 2 scanned without text", info);
            Assert.Contains("Page(s) 2-3 are a scanned image", text);
            Assert.Contains("give it pages, like \"2-3\"", text);
        }
        finally { File.Delete(path); }
    }
}
