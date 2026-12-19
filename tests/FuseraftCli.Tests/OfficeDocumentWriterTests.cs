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
    public void Pptx_RejectsAnEmptyDeck() =>
        Assert.Contains("at least one slide", Assert.Throws<ArgumentException>(() => OfficeDocumentWriter.WritePptx(new MemoryStream(), [])).Message);

    [Fact]
    public void Previews_ShowTheContentAsText()
    {
        Assert.Equal("=== Sheet: S ===\nA | 1 | ", OfficeDocumentWriter.PreviewXlsx([new XlsxSheet("S", [Row("A", 1, null)])]));
        Assert.Equal("=== Slide 1 ===\nTitle\n- one", OfficeDocumentWriter.PreviewPptx([new PptxSlide("Title", ["- one", " "])]));
    }
}
