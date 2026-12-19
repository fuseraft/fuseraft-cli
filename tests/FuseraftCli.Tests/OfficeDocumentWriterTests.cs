using System.Text.Json;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using fuseraft.Infrastructure.Util;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace FuseraftCli.Tests;

public sealed class OfficeDocumentWriterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft_office_writer_" + Guid.NewGuid().ToString("N")[..8]);

    public OfficeDocumentWriterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string Save(string name, Action<Stream> write)
    {
        var path = Path.Combine(_root, name);
        using (var file = File.Create(path)) write(file);
        return path;
    }

    private static void AssertValid(OpenXmlPackage package)
    {
        var errors = new OpenXmlValidator().Validate(package)
            .Select(e => $"{e.Part?.Uri} {e.Path?.XPath}: {e.Description}").ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    private static List<JsonElement> Row(params object?[] cells) =>
        [.. cells.Select(c => JsonSerializer.SerializeToElement(c))];

    private const string Markdown = """
        # Quarterly update

        Revenue grew **12%**, with *strong* results in `EMEA`. See [the dashboard](https://example.com/q3).

        ## Highlights

        - New customers
          - Mostly mid-market
        - Lower churn

        1. Hire two engineers
        2. Launch the beta

        > Numbers are unaudited.

        | Region | Revenue |
        |--------|--------:|
        | EMEA   | $1.2M   |
        | APAC   | $0.8M   |

        ```
        total = emea + apac
        ```

        ---

        Next steps follow.
        """;

    [Fact]
    public void Docx_IsSchemaValid_AndReadsBack()
    {
        var path = Save("update.docx", s => OfficeDocumentWriter.WriteDocx(s, Markdown));

        using (var doc = WordprocessingDocument.Open(path, false)) AssertValid(doc);
        var (text, _) = DocumentTextExtractor.Extract(path);
        Assert.Contains("Quarterly update", text);
        Assert.Contains("Revenue grew 12%, with strong results in EMEA. See the dashboard.", text);
        Assert.Contains("Mostly mid-market", text);
        Assert.Contains("EMEA | $1.2M", text);
        Assert.Contains("total = emea + apac", text);
        Assert.DoesNotContain("**", text);
        Assert.DoesNotContain("|---", text);
    }

    [Fact]
    public void Docx_StylesHeadingsBoldAndLinks()
    {
        var path = Save("styled.docx", s => OfficeDocumentWriter.WriteDocx(s, Markdown));

        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart!.Document!.Body!;
        var styles = body.Descendants<W.ParagraphStyleId>().Select(p => p.Val!.Value).ToList();
        Assert.Contains("Heading1", styles);
        Assert.Contains("Heading2", styles);
        Assert.Contains("Quote", styles);
        Assert.Contains("Code", styles);
        Assert.Contains(body.Descendants<W.Run>(), r => r.RunProperties?.Bold is not null && r.InnerText == "12%");
        var link = Assert.Single(body.Descendants<W.Hyperlink>());
        Assert.Equal("https://example.com/q3", doc.MainDocumentPart.HyperlinkRelationships.Single(h => h.Id == link.Id).Uri.ToString());
    }

    [Fact]
    public void Docx_ANewLineInAParagraph_IsALineBreak()
    {
        var path = Save("breaks.docx", s => OfficeDocumentWriter.WriteDocx(s, "**To:** The Board\n**Subject:** Q3\n\nNext paragraph."));

        using var doc = WordprocessingDocument.Open(path, false);
        var first = doc.MainDocumentPart!.Document!.Body!.Elements<W.Paragraph>().First();
        Assert.Single(first.Descendants<W.Break>());
        Assert.Equal("To: The BoardSubject: Q3", first.InnerText);
        Assert.Equal(2, doc.MainDocumentPart.Document.Body.Elements<W.Paragraph>().Count());
    }

    [Fact]
    public void Docx_NumberedListsRestartAtOne()
    {
        var path = Save("lists.docx", s => OfficeDocumentWriter.WriteDocx(s, "1. a\n2. b\n\nText between.\n\n1. c\n2. d"));

        using var doc = WordprocessingDocument.Open(path, false);
        AssertValid(doc);
        var numIds = doc.MainDocumentPart!.Document!.Body!.Descendants<W.NumberingId>().Select(n => n.Val!.Value).ToList();
        Assert.Equal(4, numIds.Count);
        Assert.Equal(numIds[0], numIds[1]);
        Assert.NotEqual(numIds[1], numIds[2]);
    }

    [Fact]
    public void Docx_IgnoresALinkThatIsNotWebOrMail()
    {
        var path = Save("link.docx", s => OfficeDocumentWriter.WriteDocx(s, "Open [this](file:///etc/passwd) now."));

        using var doc = WordprocessingDocument.Open(path, false);
        Assert.Empty(doc.MainDocumentPart!.Document!.Body!.Descendants<W.Hyperlink>());
        Assert.Contains("Open this now.", doc.MainDocumentPart.Document.Body.InnerText);
    }

    // A real 1x1 PNG, and image headers that are only as long as the size reader needs.
    internal static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    internal static byte[] PngHeader(int width, int height)
    {
        var b = new byte[33];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(b, 0);
        BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(width)).CopyTo(b, 16);
        BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(height)).CopyTo(b, 20);
        return b;
    }

    private static byte[] JpegHeader(int width, int height) =>
    [
        0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0,
        0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1,
    ];

    [Theory]
    [InlineData("png", 640, 480)]
    [InlineData("jpeg", 1024, 768)]
    [InlineData("gif", 300, 200)]
    [InlineData("bmp", 50, 70)]
    public void ImageInfo_ReadsTheSizeFromTheBytes(string kind, int width, int height)
    {
        byte[] bytes = kind switch
        {
            "png"  => PngHeader(width, height),
            "jpeg" => JpegHeader(width, height),
            "gif"  => [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a', (byte)width, (byte)(width >> 8), (byte)height, (byte)(height >> 8)],
            _      => [.. "BM"u8.ToArray(), .. new byte[16], .. BitConverter.GetBytes(width), .. BitConverter.GetBytes(-height)],
        };

        var (_, w, h) = OfficeDocumentWriter.ImageInfo(bytes, "x");

        Assert.Equal((width, height), (w, h));
    }

    [Fact]
    public void ImageInfo_RejectsAFileThatIsNotAnImage() =>
        Assert.Contains("isn't a PNG, JPEG, GIF or BMP", Assert.Throws<ArgumentException>(() =>
            OfficeDocumentWriter.ImageInfo("<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "chart.svg")).Message);

    [Fact]
    public void ImageSources_ListsEachOnce_OutsideCodeBlocks() =>
        Assert.Equal(["a.png", "b.jpg"], OfficeDocumentWriter.ImageSources(
            "![A](a.png){width=50%}\n\nSee ![b](b.jpg \"B\") and ![again](a.png).\n\n```\n![not](code.png)\n```"));

    [Fact]
    public void Docx_EmbedsImages_ScaledToFit_WithACaption()
    {
        var images = new Dictionary<string, byte[]> { ["big.png"] = PngHeader(4000, 1000), ["dot.png"] = TinyPng };
        var path = Save("pictures.docx", s => OfficeDocumentWriter.WriteDocx(s,
            "# Report\n\n![Sales by month](big.png \"Figure 1: Sales\")\n\nA dot ![dot](dot.png) inline, and the chart again:\n\n![Sales](big.png)",
            images));

        using var doc = WordprocessingDocument.Open(path, false);
        AssertValid(doc);
        var main = doc.MainDocumentPart!;
        Assert.Equal(2, main.ImageParts.Count());

        var extents = main.Document!.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().ToList();
        Assert.Equal(3, extents.Count);
        Assert.Equal(5943600L, extents[0].Cx!.Value);
        Assert.Equal(5943600L / 4, extents[0].Cy!.Value);
        Assert.Equal(9525L, extents[1].Cx!.Value);

        var ids = main.Document.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().Select(d => d.Id!.Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal("Sales by month", main.Document.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().First().Description!.Value);

        var caption = main.Document.Body!.Elements<W.Paragraph>().Single(p => p.ParagraphProperties?.ParagraphStyleId?.Val?.Value == "Caption");
        Assert.Equal("Figure 1: Sales", caption.InnerText);
        Assert.Contains("A dot  inline", main.Document.Body.InnerText);
    }

    [Fact]
    public void Docx_AnImageWidth_IsKept_AndATallImageIsCapped()
    {
        var images = new Dictionary<string, byte[]> { ["wide.png"] = PngHeader(1600, 900), ["tall.png"] = PngHeader(600, 2000) };
        var path = Save("sizes.docx", s => OfficeDocumentWriter.WriteDocx(s,
            "![a](wide.png){width=50%}\n\n![b](wide.png){width=2in}\n\n![c](tall.png)\n\nInline ![d](wide.png){width=1cm} here.",
            images));

        using var doc = WordprocessingDocument.Open(path, false);
        AssertValid(doc);
        var extents = doc.MainDocumentPart!.Document!.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent>().ToList();
        Assert.Equal(5943600L / 2, extents[0].Cx!.Value);
        Assert.Equal(914400L * 2, extents[1].Cx!.Value);
        Assert.Equal(4114800L, extents[2].Cy!.Value);
        Assert.Equal(360000L, extents[3].Cx!.Value);
        Assert.Equal(2, doc.MainDocumentPart.ImageParts.Count());
    }

    [Fact]
    public void Docx_ReadsBackWithItsImagesNamed()
    {
        var images = new Dictionary<string, byte[]> { ["c.png"] = TinyPng };
        var path = Save("named.docx", s => OfficeDocumentWriter.WriteDocx(s, "Intro.\n\n![Sales by month](c.png)\n\nLogo ![logo](c.png) inline.", images));

        var (text, info) = DocumentTextExtractor.Extract(path);

        Assert.Contains("[image: Sales by month]", text);
        Assert.Contains("Logo  inline. [image: logo]", text);
        Assert.Contains("2 image(s)", info);
    }

    [Fact]
    public void Docx_AnImageItWasNotGiven_IsAnError() =>
        Assert.Contains("wasn't found", Assert.Throws<ArgumentException>(() =>
            OfficeDocumentWriter.WriteDocx(new MemoryStream(), "![x](missing.png)")).Message);

    [Fact]
    public void Xlsx_IsSchemaValid_AndTypesItsCells()
    {
        var path = Save("expenses.xlsx", s => OfficeDocumentWriter.WriteXlsx(s,
        [
            new XlsxSheet("Expenses",
            [
                Row("Date", "Vendor", "Amount", "Share", "Zip", "Count"),
                Row("2026-03-04", "Acme", "$1,234.50", "12.5%", "02134", 3),
                Row("2026-03-05", "Globex", "€99", "50%", "10001", 4.5),
                Row(null, "Total", "=SUM(C2:C3)", null, null, true),
            ]),
            new XlsxSheet("Notes", [Row("Plain text only")], Header: false),
        ]));

        using var doc = SpreadsheetDocument.Open(path, false);
        AssertValid(doc);
        var workbook = doc.WorkbookPart!;
        var sheet = workbook.WorksheetParts.First(p => workbook.GetIdOfPart(p) == workbook.Workbook!.Sheets!.Elements<S.Sheet>().First().Id!.Value);
        var cells = sheet.Worksheet!.Descendants<S.Cell>().ToDictionary(c => c.CellReference!.Value!);

        Assert.Equal("1234.5", cells["C2"].CellValue!.Text);
        Assert.Null(cells["C2"].DataType);
        Assert.Equal("0.125", cells["D2"].CellValue!.Text);
        Assert.Equal(S.CellValues.SharedString, cells["E2"].DataType!.Value);
        Assert.Equal("10001", cells["E3"].CellValue!.Text);
        Assert.Equal(new DateTime(2026, 3, 4).ToOADate().ToString(System.Globalization.CultureInfo.InvariantCulture), cells["A2"].CellValue!.Text);
        Assert.Equal("SUM(C2:C3)", cells["C4"].CellFormula!.Text);
        Assert.Equal(cells["C3"].StyleIndex!.Value, cells["C4"].StyleIndex!.Value);
        Assert.Equal(S.CellValues.Boolean, cells["F4"].DataType!.Value);
        Assert.False(cells.ContainsKey("A4"));
        Assert.Equal(1U, cells["A1"].StyleIndex!.Value);
        Assert.NotNull(sheet.Worksheet.Descendants<S.Pane>().SingleOrDefault());
        Assert.True(workbook.Workbook.Descendants<S.CalculationProperties>().Single().FullCalculationOnLoad!.Value);
    }

    [Fact]
    public void Xlsx_ColumnFormats_StyleNumbersAndFormulas_AndKeepTextAsTyped()
    {
        var path = Save("formats.xlsx", s => OfficeDocumentWriter.WriteXlsx(s,
        [
            new XlsxSheet("Costs",
            [
                Row("Item", "Amount", "Share", "Code"),
                Row("Paper", 42.95, 0.25, "0042"),
                Row("Toner", 89.99, 0.75, "=not a formula"),
                Row("Total", "=SUM(B2:B3)", null, "123"),
            ], Formats: ["text", "currency:€", "percent", "text"]),
        ]));

        using var doc = SpreadsheetDocument.Open(path, false);
        AssertValid(doc);
        var cells = doc.WorkbookPart!.WorksheetParts.Single().Worksheet!.Descendants<S.Cell>().ToDictionary(c => c.CellReference!.Value!);
        var euro = cells["B2"].StyleIndex!.Value;
        Assert.Equal(euro, cells["B3"].StyleIndex!.Value);
        Assert.Equal(euro, cells["B4"].StyleIndex!.Value);
        Assert.NotEqual(euro, cells["C2"].StyleIndex!.Value);
        Assert.Equal(1U, cells["B1"].StyleIndex!.Value);
        Assert.Equal(S.CellValues.SharedString, cells["D3"].DataType!.Value);
        Assert.Null(cells["D3"].CellFormula);
        Assert.Equal(S.CellValues.SharedString, cells["D4"].DataType!.Value);
        Assert.True(doc.WorkbookPart.WorksheetParts.Single().Worksheet!.Descendants<S.PageSetupProperties>().Single().FitToPage!.Value);
    }

    [Fact]
    public void Xlsx_RejectsAnUnknownFormat()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            OfficeDocumentWriter.WriteXlsx(new MemoryStream(), [new XlsxSheet("S", [Row(1)], Formats: ["money"])]));
        Assert.Contains("isn't one of", ex.Message);
    }

    [Fact]
    public void Xlsx_ABlankCellKeepsLaterCellsInTheirColumns()
    {
        var path = Save("gaps.xlsx", s => OfficeDocumentWriter.WriteXlsx(s, [new XlsxSheet("S", [Row("A", "B", "C"), Row("x", null, "z")])]));

        Assert.Contains("x |  | z", DocumentTextExtractor.ExtractSheet(path, "S").Text);
    }

    [Fact]
    public void Xlsx_AFormulaReadsBackAsItsFormula()
    {
        var path = Save("formula.xlsx", s => OfficeDocumentWriter.WriteXlsx(s, [new XlsxSheet("S", [Row("A", "B"), Row(1, "=A2*2")])]));

        Assert.Contains("1 | =A2*2", DocumentTextExtractor.ExtractSheet(path, "S").Text);
    }

    [Fact]
    public void Xlsx_ReadsBackThroughTheExtractor()
    {
        var path = Save("back.xlsx", s => OfficeDocumentWriter.WriteXlsx(s,
            [new XlsxSheet("Q1", [Row("Name", "Score"), Row("Ana", 91), Row("Bo", "87")])]));

        Assert.Equal(["Q1"], DocumentTextExtractor.ListSheets(path));
        var (text, rows) = DocumentTextExtractor.ExtractSheet(path, "Q1");
        Assert.Equal(3, rows);
        Assert.Contains("Ana | 91", text);
        Assert.Contains("Bo | 87", text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bad/Name")]
    [InlineData("This sheet name is much too long to fit")]
    public void Xlsx_RejectsABadSheetName(string name)
    {
        var ex = Assert.Throws<ArgumentException>(() => OfficeDocumentWriter.WriteXlsx(new MemoryStream(), [new XlsxSheet(name, [])]));
        Assert.Contains("isn't allowed", ex.Message);
    }

    [Fact]
    public void Xlsx_RejectsDuplicateSheetNames()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            OfficeDocumentWriter.WriteXlsx(new MemoryStream(), [new XlsxSheet("Data", []), new XlsxSheet("data", [])]));
        Assert.Contains("Two sheets", ex.Message);
    }

    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void ColumnName_CountsLikeExcel(int index, string expected) =>
        Assert.Equal(expected, OfficeDocumentWriter.ColumnName(index));

    [Fact]
    public void Pptx_IsSchemaValid_AndReadsBack()
    {
        var path = Save("deck.pptx", s => OfficeDocumentWriter.WritePptx(s,
        [
            new PptxSlide("Q3 review", Subtitle: "Finance & Ops <team>"),
            new PptxSlide("Highlights", ["Revenue up **12%**", "  Mostly EMEA", "- Churn down"]),
        ]));

        using (var doc = PresentationDocument.Open(path, false)) AssertValid(doc);
        var (text, info) = DocumentTextExtractor.Extract(path);
        Assert.Contains("2 slide(s)", info);
        Assert.Contains("Finance & Ops <team>", text);
        Assert.Contains("Revenue up 12%", text);
        Assert.Contains("Churn down", text);
        Assert.DoesNotContain("- Churn", text);
    }

    [Fact]
    public void Pptx_PlacesImages_BesideBullets_OrUnderTheTitle_AndReadsThemBack()
    {
        var images = new Dictionary<string, byte[]> { ["chart.png"] = PngHeader(1600, 900), ["logo.png"] = PngHeader(100, 100) };
        var path = Save("pictures.pptx", s => OfficeDocumentWriter.WritePptx(s,
        [
            new PptxSlide("Results", ["Revenue up 18%", "Margins steady"], Image: "chart.png"),
            new PptxSlide("Sales by month", Image: "chart.png", Caption: "Figure 1: Sales by month"),
            new PptxSlide("Thanks", Image: "logo.png"),
            new PptxSlide("Q3 review", Subtitle: "Board update"),
        ], images));

        using (var doc = PresentationDocument.Open(path, false))
        {
            AssertValid(doc);
            var slides = doc.PresentationPart!.SlideParts.ToList();
            Assert.Equal(2, slides.SelectMany(p => p.ImageParts).Distinct().Count());

            var pics = slides.Select(p => p.Slide!.Descendants<DocumentFormat.OpenXml.Presentation.Picture>().SingleOrDefault()).ToList();
            var beside = pics[0]!.ShapeProperties!.Transform2D!;
            var full = pics[1]!.ShapeProperties!.Transform2D!;
            var logo = pics[2]!.ShapeProperties!.Transform2D!;
            Assert.True(beside.Offset!.X!.Value > 12192000 / 2 - 365760, "the picture sits in the right half beside the bullets");
            Assert.Equal(1600200L + 91440, beside.Offset.Y!.Value);
            Assert.True(full.Extents!.Cx!.Value > beside.Extents!.Cx!.Value);
            Assert.Equal(1600.0 / 900, full.Extents.Cx!.Value / (double)full.Extents.Cy!.Value, 2);
            Assert.Equal(100L * 9525, logo.Extents!.Cx!.Value);
            Assert.Null(pics[3]);
        }

        var (text, info) = DocumentTextExtractor.Extract(path);
        Assert.Contains("4 slide(s), 3 image(s)", info);
        Assert.Contains("[image: Figure 1: Sales by month]", text);
        Assert.Contains("Figure 1: Sales by month\n[image:", text.ReplaceLineEndings("\n"));
        Assert.Contains("[image: chart]", text);
    }

    [Fact]
    public void Pptx_AnImageItWasNotGiven_IsAnError() =>
        Assert.Contains("wasn't found", Assert.Throws<ArgumentException>(() =>
            OfficeDocumentWriter.WritePptx(new MemoryStream(), [new PptxSlide("T", Image: "missing.png")])).Message);

    [Fact]
    public void Pptx_RejectsAnEmptyDeck() =>
        Assert.Contains("at least one slide", Assert.Throws<ArgumentException>(() => OfficeDocumentWriter.WritePptx(new MemoryStream(), [])).Message);

    [Fact]
    public void Previews_ShowTheContentAsText()
    {
        Assert.Equal("=== Sheet: S ===\nA | 1 | ", OfficeDocumentWriter.PreviewXlsx([new XlsxSheet("S", [Row("A", 1, null)])]));
        Assert.Equal("=== Slide 1 ===\nTitle\n- one", OfficeDocumentWriter.PreviewPptx([new PptxSlide("Title", ["- one", " "])]));
        Assert.Equal("=== Slide 1 ===\nChart\n[image: c.png — Sales]", OfficeDocumentWriter.PreviewPptx([new PptxSlide("Chart", Image: "c.png", Caption: "Sales")]));
    }
}
