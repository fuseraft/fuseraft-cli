using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace fuseraft.Infrastructure.Util;

/// <summary>
/// Extracts plain text from documents: PDF, Office, OpenDocument and Outlook files, and (when asked for) the text formats
/// that read better converted (email, RTF, HTML, CSV). Used by <see cref="ContextStore"/> at import time and by
/// <see cref="Plugins.DocumentPlugin"/> at agent runtime.
/// </summary>
public static class DocumentTextExtractor
{
    public static readonly IReadOnlySet<string> SupportedExtensions =
        new HashSet<string>([".pdf", ".docx", ".pptx", ".xlsx", ".odt", ".ods", ".odp", ".msg"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Text files whose raw form reads badly. Kept apart from <see cref="SupportedExtensions"/> so that a team's context
    /// sources, which read these as text, keep meaning what they did.
    /// </summary>
    public static readonly IReadOnlySet<string> TextFormatExtensions =
        new HashSet<string>([".eml", ".rtf", ".html", ".htm", ".csv", ".tsv"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The rows of a CSV that <see cref="Extract"/> shows; document_get_sheet reads the rest.</summary>
    internal const int CsvPreviewRows = 100;

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path));

    public static bool IsSupported(string path, bool includeTextFormats) =>
        IsSupported(path) || (includeTextFormats && TextFormatExtensions.Contains(Path.GetExtension(path)));

    /// <summary>Every extension <see cref="Extract"/> reads, for error messages.</summary>
    public static string SupportedList => string.Join(", ", SupportedExtensions.Concat(TextFormatExtensions));

    /// <summary>
    /// Extracts plain text from <paramref name="path"/>.
    /// Returns the extracted text and a short info line (e.g. "PDF — 12 page(s)").
    /// Throws <see cref="NotSupportedException"/> for unsupported extensions.
    /// </summary>
    public static (string Text, string Info) Extract(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".pdf"  => ExtractPdf(path),
            ".docx" => ExtractDocx(path),
            ".pptx" => ExtractPptx(path),
            ".xlsx" => ExtractXlsx(path),
            ".odt" or ".ods" or ".odp" => OpenDocumentReader.Extract(path),
            ".eml" or ".msg" => EmailReader.Extract(path),
            ".rtf" => ExtractRtf(path),
            ".html" or ".htm" => ExtractHtml(path),
            ".csv" or ".tsv" => ExtractCsv(path),
            _ => throw new NotSupportedException($"Unsupported document format: {ext}")
        };
    }

    /// <summary>Returns the sheet names in an Excel file.</summary>
    public static IReadOnlyList<string> ListSheets(string path)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        return doc.WorkbookPart?.Workbook?.Sheets?.Elements<Sheet>()
            .Select(s => s.Name?.Value ?? string.Empty)
            .ToList() ?? [];
    }

    /// <summary>
    /// Extracts a single sheet from an Excel file as pipe-delimited rows.
    /// </summary>
    public static (string Text, int RowCount) ExtractSheet(string path, string sheetName, int maxRows = 0) =>
        ExtractRows(path, sheetName, maxRows, startRow: 1) is var r ? (r.Text, r.RowCount) : default;

    /// <summary>
    /// Rows <paramref name="startRow"/> (1-based) onward of a sheet, or of a CSV/TSV file, as pipe-delimited lines, with how
    /// many rows the sheet has. An empty <paramref name="sheetName"/> means the first sheet.
    /// </summary>
    public static (string Text, int RowCount, int TotalRows) ExtractRows(string path, string sheetName, int maxRows, int startRow)
    {
        startRow = Math.Max(1, startRow);
        if (Path.GetExtension(path).ToLowerInvariant() is ".csv" or ".tsv")
        {
            var rows = CsvTable.Read(path);
            var shown = rows.Skip(startRow - 1).Take(maxRows > 0 ? maxRows : int.MaxValue).Count();
            return (CsvTable.Format(rows, startRow, maxRows), shown, rows.Count);
        }

        using var doc = SpreadsheetDocument.Open(path, false);
        var workbookPart = doc.WorkbookPart
            ?? throw new InvalidOperationException("Workbook has no parts.");

        var sharedStrings = BuildSharedStrings(workbookPart);

        var sheets = workbookPart.Workbook?.Sheets?.Elements<Sheet>().ToList() ?? [];
        var sheet = (string.IsNullOrWhiteSpace(sheetName)
            ? sheets.FirstOrDefault()
            : sheets.FirstOrDefault(s => string.Equals(s.Name?.Value, sheetName, StringComparison.OrdinalIgnoreCase)))
            ?? throw new KeyNotFoundException($"Sheet '{sheetName}' not found.");
        sheetName = sheet.Name?.Value ?? sheetName;

        if (sheet.Id?.Value is null)
            throw new InvalidOperationException($"Sheet '{sheetName}' has no part ID.");

        var wsPart = (WorksheetPart)workbookPart.GetPartById(sheet.Id.Value);
        var data = wsPart.Worksheet?.GetFirstChild<SheetData>();
        if (data is null) return (string.Empty, 0, 0);

        var sb = new StringBuilder();
        int rowCount = 0, total = 0;
        foreach (var row in data.Elements<Row>())
        {
            total++;
            if (total < startRow || (maxRows > 0 && rowCount >= maxRows)) continue;
            var cells = RowValues(row, sharedStrings);
            sb.AppendLine(string.Join(" | ", cells));
            rowCount++;
        }
        return (sb.ToString().Trim(), rowCount, total);
    }

    // Text formats

    private static (string Text, string Info) ExtractRtf(string path)
    {
        var text = RtfText.Convert(System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path)));
        return (text, $"RTF — ~{text.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Length:N0} word(s)");
    }

    private static (string Text, string Info) ExtractHtml(string path)
    {
        var (title, text) = Plugins.HtmlText.Convert(CsvTable.ReadText(path));
        return (text, string.IsNullOrWhiteSpace(title) ? "HTML page" : $"HTML page — {title.Trim()}");
    }

    private static (string Text, string Info) ExtractCsv(string path)
    {
        var rows = CsvTable.Read(path);
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var kind = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        var text = CsvTable.Format(rows, 1, CsvPreviewRows);
        if (rows.Count > CsvPreviewRows)
            text += $"\n\n[Rows 1–{CsvPreviewRows} of {rows.Count:N0}. document_get_sheet reads more: give it startRow and maxRows.]";
        return (text, $"{kind} — {rows.Count:N0} row(s), {columns} column(s)");
    }

    // PDF

    private static (string Text, string Info) ExtractPdf(string path)
    {
        using var pdf = PdfDocument.Open(path);
        var pages = pdf.GetPages().ToList();
        var sb    = new StringBuilder();
        var scanned = new List<int>();
        foreach (var page in pages)
        {
            var text = page.Text;
            if (!string.IsNullOrWhiteSpace(text))
                sb.AppendLine(text);
            else if (PdfPageImages.IsScanned(page))
                scanned.Add(page.Number);
        }
        if (scanned.Count > 0)
            sb.AppendLine($"[{(scanned.Count == pages.Count ? "Every page is" : $"Page(s) {PdfPageImages.Ranges(scanned)} are")} a scanned image with no text. " +
                          $"inspect_file shows them as pictures to read: give it pages, like \"{PdfPageImages.Ranges(scanned.Take(PdfPageImages.MaxPages).ToList())}\".]");
        return (sb.ToString().Trim(), $"PDF — {pages.Count} page(s){(scanned.Count > 0 ? $", {scanned.Count} scanned without text" : "")}");
    }

    // DOCX

    private static (string Text, string Info) ExtractDocx(string path)
    {
        using var doc  = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return (string.Empty, "DOCX — empty document");

        var sb = new StringBuilder();
        var images = 0;
        foreach (var elem in body.ChildElements)
        {
            if (elem is Paragraph para)
            {
                // A picture has no text; name it by its description so a reader knows it's there.
                var pictures = para.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>().ToList();
                images += pictures.Count;
                var text = para.InnerText + string.Concat(pictures.Select(p =>
                    $"{(para.InnerText.Length > 0 ? " " : "")}[image: {(string.IsNullOrWhiteSpace(p.Description?.Value) ? p.Name?.Value ?? "picture" : p.Description.Value)}]"));
                if (!string.IsNullOrWhiteSpace(text))
                    sb.AppendLine(text);
            }
            else if (elem is DocumentFormat.OpenXml.Wordprocessing.Table table)
            {
                foreach (var row in table.Elements<TableRow>())
                {
                    var cells = row.Elements<TableCell>()
                        .Select(c => c.InnerText.Trim())
                        .Where(t => !string.IsNullOrEmpty(t));
                    sb.AppendLine(string.Join(" | ", cells));
                }
            }
        }

        var extracted = sb.ToString().Trim();
        var wordCount = extracted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return (extracted, $"DOCX — ~{wordCount:N0} word(s){(images > 0 ? $", {images} image(s)" : "")}");
    }

    // PPTX

    private static (string Text, string Info) ExtractPptx(string path)
    {
        using var pres = PresentationDocument.Open(path, false);
        var part       = pres.PresentationPart;
        // The slide list holds the order the deck shows; the slide parts are in the order they were added.
        var slideParts = (part?.Presentation?.SlideIdList?.Elements<DocumentFormat.OpenXml.Presentation.SlideId>() ?? [])
            .Select(id => id.RelationshipId?.Value is { } rel ? part!.GetPartById(rel) as SlidePart : null)
            .OfType<SlidePart>()
            .ToList();
        var sb       = new StringBuilder();
        int slideNum = 0;
        var images   = 0;

        foreach (var slidePart in slideParts)
        {
            slideNum++;
            sb.AppendLine($"=== Slide {slideNum} ===");
            // One line per paragraph: a bold word is a run of its own, and must stay on its paragraph's line.
            foreach (var paragraph in slidePart.Slide?.Descendants<DocumentFormat.OpenXml.Drawing.Paragraph>() ?? [])
            {
                var text = string.Concat(paragraph.Descendants().Select(e => e switch
                {
                    DocumentFormat.OpenXml.Drawing.Text t => t.Text,
                    DocumentFormat.OpenXml.Drawing.Break => " ",
                    _ => "",
                })).Trim();
                if (text.Length > 0)
                    sb.AppendLine(text);
            }
            foreach (var picture in slidePart.Slide?.Descendants<DocumentFormat.OpenXml.Presentation.Picture>() ?? [])
            {
                var props = picture.NonVisualPictureProperties?.NonVisualDrawingProperties;
                sb.AppendLine($"[image: {(string.IsNullOrWhiteSpace(props?.Description?.Value) ? props?.Name?.Value ?? "picture" : props.Description.Value)}]");
                images++;
            }
            sb.AppendLine();
        }

        return (sb.ToString().Trim(), $"PPTX — {slideParts.Count} slide(s){(images > 0 ? $", {images} image(s)" : "")}");
    }

    // XLSX

    private static (string Text, string Info) ExtractXlsx(string path)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        var workbookPart = doc.WorkbookPart;
        if (workbookPart is null) return (string.Empty, "XLSX — empty workbook");

        var sharedStrings = BuildSharedStrings(workbookPart);
        var sheets = workbookPart.Workbook?.Sheets?.Elements<Sheet>().ToList() ?? [];
        var sb = new StringBuilder();
        int totalRows = 0;

        foreach (var sheet in sheets)
        {
            sb.AppendLine($"=== Sheet: {sheet.Name} ===");
            if (sheet.Id?.Value is null) continue;
            var wsPart = (WorksheetPart)workbookPart.GetPartById(sheet.Id.Value);
            var data   = wsPart.Worksheet?.GetFirstChild<SheetData>();
            if (data is null) continue;

            foreach (var row in data.Elements<Row>())
            {
                var cells = RowValues(row, sharedStrings);
                sb.AppendLine(string.Join(" | ", cells));
                totalRows++;
            }
            sb.AppendLine();
        }

        return (sb.ToString().Trim(), $"XLSX — {sheets.Count} sheet(s), {totalRows:N0} row(s)");
    }

    // Helpers

    private static List<string> BuildSharedStrings(WorkbookPart workbookPart) =>
        workbookPart.SharedStringTablePart?.SharedStringTable
            ?.Elements<SharedStringItem>()
            .Select(s => s.InnerText)
            .ToList() ?? [];

    // A row's values in column order, an empty one for each cell the file leaves out, so a value after a gap stays in its column.
    private static List<string> RowValues(Row row, List<string> sharedStrings)
    {
        var values = new List<string>();
        foreach (var cell in row.Elements<Cell>())
        {
            if (ColumnIndex(cell.CellReference?.Value) is { } column)
                while (values.Count < column) values.Add(string.Empty);
            values.Add(GetCellValue(cell, sharedStrings));
        }
        return values;
    }

    private static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var index = 0;
        var letters = 0;
        foreach (var ch in reference)
        {
            if (ch is < 'A' or > 'Z') break;
            index = index * 26 + (ch - 'A' + 1);
            letters++;
        }
        return letters is > 0 and <= 3 ? index - 1 : null;
    }

    private static string GetCellValue(Cell cell, List<string> sharedStrings)
    {
        // A formula nothing has calculated yet (a file a program wrote) has no value to show, so show the formula.
        if (cell.CellValue is null && cell.CellFormula?.Text is { Length: > 0 } formula)
            return "=" + formula;
        var value = cell.CellValue?.Text ?? string.Empty;
        if (cell.DataType?.Value == CellValues.SharedString
            && int.TryParse(value, out var idx)
            && (uint)idx < (uint)sharedStrings.Count)
            return sharedStrings[idx];
        return value;
    }
}
