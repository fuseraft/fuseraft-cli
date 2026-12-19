using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace fuseraft.Infrastructure.Util;

/// <summary>One worksheet for <see cref="OfficeDocumentWriter.WriteXlsx"/>: cells are JSON values, strings parsed for numbers, dates and formulas; <c>Formats</c> names each column's number format.</summary>
public sealed record XlsxSheet(string Name, List<List<JsonElement>> Rows, bool Header = true, List<string>? Formats = null);

/// <summary>
/// One slide for <see cref="OfficeDocumentWriter.WritePptx"/>: with an image, the picture sits beside the bullets, or fills the
/// slide under the title when there are none; with neither bullets nor an image it is a title slide.
/// </summary>
public sealed record PptxSlide(string Title, List<string>? Bullets = null, string? Subtitle = null, string? Image = null, string? Caption = null);

/// <summary>Writes Word, Excel and PowerPoint files with OpenXml alone, so nothing has to be installed on the host.</summary>
public static partial class OfficeDocumentWriter
{
    // ── Word ────────────────────────────────────────────────────────────────

    private const int BulletNumId = 1;
    private const int BulletAbstractId = 1;
    private const int DecimalAbstractId = 2;

    /// <summary>
    /// Writes a .docx built from a Markdown subset: headings, paragraphs, lists, quotes, tables, code blocks, rules, images, and
    /// inline bold, italic, code and links. <paramref name="images"/> holds the bytes of each image the Markdown names, by its
    /// source as written (see <see cref="ImageSources"/>).
    /// </summary>
    public static void WriteDocx(Stream stream, string markdown, IReadOnlyDictionary<string, byte[]>? images = null)
    {
        using var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.AddNewPart<StyleDefinitionsPart>().Styles = DocxStyles();
        var ctx = new DocxContext(main, images ?? new Dictionary<string, byte[]>());

        var body = new W.Body();
        var numberedLists = new List<int>();
        var lines = (markdown ?? string.Empty).ReplaceLineEndings("\n").Split('\n');
        var paragraph = new List<string>();
        var lastWasNumbered = false;

        // In a document a new line means a new line, so the lines of one paragraph are kept apart by breaks, not joined.
        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var p = new W.Paragraph();
            for (var n = 0; n < paragraph.Count; n++)
            {
                if (n > 0) p.Append(new W.Run(new W.Break()));
                p.Append(InlineRuns(ctx, paragraph[n].TrimEnd('\\').Trim(), bold: false));
            }
            body.Append(p);
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            var numberedNow = false;

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal); i++)
                    code.Add(lines[i]);
                foreach (var codeLine in code.Count == 0 ? [string.Empty] : code)
                    body.Append(new W.Paragraph(
                        new W.ParagraphProperties { ParagraphStyleId = new W.ParagraphStyleId { Val = "Code" } },
                        TextRun(codeLine, new Inline())));
            }
            else if (trimmed.Length == 0)
            {
                FlushParagraph();
            }
            else if (HeadingRegex().Match(trimmed) is { Success: true } heading)
            {
                FlushParagraph();
                body.Append(DocxParagraph(ctx, heading.Groups[2].Value.Trim(), $"Heading{heading.Groups[1].Value.Length}"));
            }
            else if (RuleRegex().IsMatch(trimmed))
            {
                FlushParagraph();
                body.Append(new W.Paragraph(new W.ParagraphProperties
                {
                    ParagraphBorders = new W.ParagraphBorders(new W.BottomBorder { Val = W.BorderValues.Single, Size = 6, Space = 1, Color = "BFBFBF" }),
                }));
            }
            else if (BulletRegex().Match(line) is { Success: true } bullet)
            {
                FlushParagraph();
                body.Append(DocxListItem(ctx, bullet.Groups[2].Value, IndentLevel(bullet.Groups[1].Value), BulletNumId));
            }
            else if (NumberedRegex().Match(line) is { Success: true } numbered)
            {
                FlushParagraph();
                if (!lastWasNumbered) numberedLists.Add(BulletNumId + 1 + numberedLists.Count);
                body.Append(DocxListItem(ctx, numbered.Groups[2].Value, IndentLevel(numbered.Groups[1].Value), numberedLists[^1]));
                numberedNow = true;
            }
            else if (trimmed.StartsWith('>'))
            {
                FlushParagraph();
                body.Append(DocxParagraph(ctx, trimmed.TrimStart('>').Trim(), "Quote"));
            }
            else if (IsTableRow(trimmed))
            {
                FlushParagraph();
                var rows = new List<string>();
                for (; i < lines.Length && IsTableRow(lines[i].Trim()); i++) rows.Add(lines[i].Trim());
                i--;
                body.Append(DocxTable(ctx, rows));
                body.Append(new W.Paragraph(new W.ParagraphProperties { SpacingBetweenLines = new W.SpacingBetweenLines { After = "0" } }));
            }
            else if (ImageLineRegex().Match(trimmed) is { Success: true } image)
            {
                FlushParagraph();
                body.Append(new W.Paragraph(
                    new W.ParagraphProperties { KeepNext = image.Groups["title"].Success ? new W.KeepNext() : null, Justification = new W.Justification { Val = W.JustificationValues.Center } },
                    ctx.Picture(image.Groups["src"].Value, image.Groups["alt"].Value, ImageWidth(image))));
                if (image.Groups["title"].Success && image.Groups["title"].Value.Trim().Length > 0)
                    body.Append(DocxParagraph(ctx, image.Groups["title"].Value.Trim(), "Caption"));
            }
            else
            {
                paragraph.Add(trimmed);
            }

            // A numbered list continues across its own nested bullets and blank lines; anything else ends it.
            if (numberedNow) lastWasNumbered = true;
            else if (trimmed.Length > 0 && !(lastWasNumbered && BulletRegex().IsMatch(line) && line.StartsWith(' '))) lastWasNumbered = false;
        }
        FlushParagraph();

        main.AddNewPart<NumberingDefinitionsPart>().Numbering = DocxNumbering(numberedLists);
        main.Document = new W.Document(body);
    }

    private static int IndentLevel(string leading) => Math.Min(leading.Replace("\t", "    ").Length / 2, 8);

    private static bool IsTableRow(string line) => line.Length > 1 && line.StartsWith('|') && line.EndsWith('|');

    private static W.Paragraph DocxParagraph(DocxContext ctx, string text, string? style)
    {
        var p = new W.Paragraph();
        if (style is not null)
            p.Append(new W.ParagraphProperties { ParagraphStyleId = new W.ParagraphStyleId { Val = style } });
        p.Append(InlineRuns(ctx, text, bold: false));
        return p;
    }

    private static W.Paragraph DocxListItem(DocxContext ctx, string text, int level, int numId)
    {
        var p = new W.Paragraph(new W.ParagraphProperties
        {
            ParagraphStyleId = new W.ParagraphStyleId { Val = "ListParagraph" },
            NumberingProperties = new W.NumberingProperties(
                new W.NumberingLevelReference { Val = level },
                new W.NumberingId { Val = numId }),
        });
        p.Append(InlineRuns(ctx, text.Trim(), bold: false));
        return p;
    }

    private static W.Table DocxTable(DocxContext ctx, List<string> rows)
    {
        var cells = rows.Select(SplitTableRow).ToList();
        var hasHeader = cells.Count > 1 && cells[1].All(c => TableSeparatorRegex().IsMatch(c));
        if (hasHeader) cells.RemoveAt(1);
        var columns = cells.Max(r => r.Count);
        var width = 9360 / Math.Max(columns, 1);

        var table = new W.Table(
            new W.TableProperties
            {
                TableStyle = new W.TableStyle { Val = "TableGrid" },
                TableWidth = new W.TableWidth { Width = "5000", Type = W.TableWidthUnitValues.Pct },
            },
            new W.TableGrid(Enumerable.Range(0, columns).Select(_ => new W.GridColumn { Width = width.ToString(CultureInfo.InvariantCulture) })));

        for (var r = 0; r < cells.Count; r++)
        {
            var header = hasHeader && r == 0;
            var row = new W.TableRow();
            if (header) row.Append(new W.TableRowProperties(new W.TableHeader()));
            for (var c = 0; c < columns; c++)
            {
                var text = c < cells[r].Count ? cells[r][c] : string.Empty;
                var cell = new W.TableCell();
                if (header)
                    cell.Append(new W.TableCellProperties
                    {
                        Shading = new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = "D9E2F3" },
                    });
                var p = new W.Paragraph(new W.ParagraphProperties { SpacingBetweenLines = new W.SpacingBetweenLines { After = "0" } });
                p.Append(InlineRuns(ctx, text, bold: header));
                cell.Append(p);
                row.Append(cell);
            }
            table.Append(row);
        }
        return table;
    }

    private static List<string> SplitTableRow(string row) =>
        [.. row.Trim().Trim('|').Split('|').Select(c => c.Trim())];

    private sealed record Inline(bool Bold = false, bool Italic = false, bool Code = false);

    // 6.5in wide, the page between margins; 4.5in tall unless a width is given, so one picture can't fill a page by itself.
    private const long MaxImageWidth = 5943600, DefaultMaxImageHeight = 4114800, MaxImageHeight = 8229600, EmuPerPixel = 9525;

    private sealed record ImageRef(string Src, long? Width);

    // {width=50%}, {width=3in} or {width=8cm} after an image, as Pandoc writes it; null without one.
    private static long? ImageWidth(Match m)
    {
        if (!m.Groups["width"].Success) return null;
        var value = double.Parse(m.Groups["width"].Value, CultureInfo.InvariantCulture);
        var emu = m.Groups["unit"].Value switch
        {
            "%"  => MaxImageWidth * value / 100,
            "in" => value * 914400,
            _    => value * 360000,
        };
        return (long)Math.Clamp(emu, 9525, MaxImageWidth);
    }

    /// <summary>The image sources a document's Markdown names, outside code blocks, each once, as written.</summary>
    public static IReadOnlyList<string> ImageSources(string markdown)
    {
        var sources = new List<string>();
        var inCode = false;
        foreach (var line in (markdown ?? string.Empty).ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Trim().StartsWith("```", StringComparison.Ordinal)) { inCode = !inCode; continue; }
            if (inCode) continue;
            foreach (Match m in InlineRegex().Matches(line))
                if (m.Groups["src"].Success && !sources.Contains(m.Groups["src"].Value, StringComparer.Ordinal))
                    sources.Add(m.Groups["src"].Value);
        }
        return sources;
    }

    // One document's images: each file is embedded once however often it's shown, and each picture gets its own id.
    private sealed class DocxContext(MainDocumentPart main, IReadOnlyDictionary<string, byte[]> images)
    {
        private readonly Dictionary<string, (string RelId, int Width, int Height)> _embedded = new(StringComparer.Ordinal);
        private uint _nextId = 1;

        public MainDocumentPart Main { get; } = main;

        public W.Run Picture(string src, string alt, long? width = null)
        {
            if (!_embedded.TryGetValue(src, out var embedded))
            {
                if (!images.TryGetValue(src, out var bytes))
                    throw new ArgumentException($"Image '{src}' wasn't found.");
                var (type, w, h) = ImageInfo(bytes, src);
                var part = Main.AddImagePart(type);
                using (var data = new MemoryStream(bytes)) part.FeedData(data);
                embedded = (Main.GetIdOfPart(part), w, h);
                _embedded[src] = embedded;
            }

            // A width given is kept (within the page); otherwise the picture keeps its own size, shrunk to fit.
            double naturalCx = embedded.Width * (double)EmuPerPixel, naturalCy = embedded.Height * (double)EmuPerPixel;
            var scale = width is { } wanted
                ? Math.Min(wanted / naturalCx, MaxImageHeight / naturalCy)
                : Math.Min(1.0, Math.Min(MaxImageWidth / naturalCx, DefaultMaxImageHeight / naturalCy));
            var image = (embedded.RelId, Cx: (long)(naturalCx * scale), Cy: (long)(naturalCy * scale));

            var id = _nextId++;
            var name = SecurityElement.Escape(Path.GetFileName(src));
            var description = SecurityElement.Escape(alt);
            return new W.Run(new W.Drawing(
                "<w:drawing xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" " +
                "xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\" " +
                "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
                "xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\" " +
                "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                "<wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\">" +
                $"<wp:extent cx=\"{image.Cx}\" cy=\"{image.Cy}\"/><wp:effectExtent l=\"0\" t=\"0\" r=\"0\" b=\"0\"/>" +
                $"<wp:docPr id=\"{id}\" name=\"Picture {id}\" descr=\"{description}\"/>" +
                "<wp:cNvGraphicFramePr><a:graphicFrameLocks noChangeAspect=\"1\"/></wp:cNvGraphicFramePr>" +
                "<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:pic>" +
                $"<pic:nvPicPr><pic:cNvPr id=\"0\" name=\"{name}\" descr=\"{description}\"/><pic:cNvPicPr/></pic:nvPicPr>" +
                $"<pic:blipFill><a:blip r:embed=\"{image.RelId}\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>" +
                $"<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{image.Cx}\" cy=\"{image.Cy}\"/></a:xfrm>" +
                "<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr>" +
                "</pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing>"));
        }
    }

    /// <summary>An image's type and pixel size, read from its bytes; a file that isn't PNG, JPEG, GIF or BMP is an error.</summary>
    internal static (PartTypeInfo Type, int Width, int Height) ImageInfo(byte[] b, string src)
    {
        static int Be16(byte[] b, int i) => (b[i] << 8) | b[i + 1];
        static int Le16(byte[] b, int i) => b[i] | (b[i + 1] << 8);

        (PartTypeInfo, int, int)? info = null;
        if (b.Length >= 24 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G')
            info = (ImagePartType.Png, (Be16(b, 16) << 16) | Be16(b, 18), (Be16(b, 20) << 16) | Be16(b, 22));
        else if (b.Length >= 10 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F')
            info = (ImagePartType.Gif, Le16(b, 6), Le16(b, 8));
        else if (b.Length >= 26 && b[0] == 'B' && b[1] == 'M')
            info = (ImagePartType.Bmp, BitConverter.ToInt32(b, 18), Math.Abs(BitConverter.ToInt32(b, 22)));
        else if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8)
        {
            for (var i = 2; i + 9 < b.Length;)
            {
                if (b[i] != 0xFF) { i++; continue; }
                var marker = b[i + 1];
                if (marker is 0xD8 or 0x01 or 0xFF || marker is >= 0xD0 and <= 0xD7) { i += marker == 0xFF ? 1 : 2; continue; }
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                {
                    info = (ImagePartType.Jpeg, Be16(b, i + 7), Be16(b, i + 5));
                    break;
                }
                i += 2 + Be16(b, i + 2);
            }
        }

        if (info is not { } found)
            throw new ArgumentException($"Image '{src}' isn't a PNG, JPEG, GIF or BMP file.");
        if (found.Item2 <= 0 || found.Item3 <= 0 || found.Item2 > 100_000 || found.Item3 > 100_000)
            throw new ArgumentException($"Image '{src}' has a size that can't be read.");
        return found;
    }

    private static IEnumerable<OpenXmlElement> InlineRuns(DocxContext ctx, string text, bool bold)
    {
        foreach (var (segment, style, url, image) in ParseInline(text, new Inline(Bold: bold)))
        {
            if (image is not null)
            {
                yield return ctx.Picture(image.Src, segment, image.Width);
            }
            else if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
            {
                var rel = ctx.Main.AddHyperlinkRelationship(uri, isExternal: true);
                var run = TextRun(segment, style);
                run.RunProperties ??= new W.RunProperties();
                run.RunProperties.Color = new W.Color { Val = "0563C1" };
                run.RunProperties.Underline = new W.Underline { Val = W.UnderlineValues.Single };
                yield return new W.Hyperlink(run) { Id = rel.Id };
            }
            else
            {
                yield return TextRun(segment, style);
            }
        }
    }

    private static W.Run TextRun(string text, Inline style)
    {
        var run = new W.Run();
        if (style.Bold || style.Italic || style.Code)
            run.RunProperties = new W.RunProperties
            {
                RunFonts = style.Code ? new W.RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" } : null,
                Bold = style.Bold ? new W.Bold() : null,
                Italic = style.Italic ? new W.Italic() : null,
            };
        run.Append(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return run;
    }

    // Splits ![alt](image), **bold**, *italic*/_italic_, `code` and [text](url) into styled segments; anything unmatched is plain
    // text. An image comes back as its alt text with Image set to its source.
    private static IEnumerable<(string Text, Inline Style, string? Url, ImageRef? Image)> ParseInline(string text, Inline outer)
    {
        var pos = 0;
        foreach (Match m in InlineRegex().Matches(text))
        {
            if (m.Index > pos) yield return (text[pos..m.Index], outer, null, null);
            if (m.Groups["src"].Success)
                yield return (m.Groups["alt"].Value, outer, null, new ImageRef(m.Groups["src"].Value, ImageWidth(m)));
            else if (m.Groups["bold"].Success)
                foreach (var inner in ParseInline(m.Groups["bold"].Value, outer with { Bold = true })) yield return inner;
            else if (m.Groups["italic"].Success || m.Groups["italic2"].Success)
                foreach (var inner in ParseInline(m.Groups["italic"].Success ? m.Groups["italic"].Value : m.Groups["italic2"].Value, outer with { Italic = true })) yield return inner;
            else if (m.Groups["code"].Success)
                yield return (m.Groups["code"].Value, outer with { Code = true }, null, null);
            else
                yield return (m.Groups["label"].Value, outer, m.Groups["url"].Value, null);
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) yield return (text[pos..], outer, null, null);
    }

    private static W.Styles DocxStyles()
    {
        static W.Style Paragraph(string id, string name, W.StyleParagraphProperties? pPr = null, W.StyleRunProperties? rPr = null, bool isDefault = false) =>
            new(new W.StyleName { Val = name }, new W.BasedOn { Val = isDefault ? null : "Normal" }, new W.NextParagraphStyle { Val = "Normal" },
                new W.PrimaryStyle(), pPr ?? new W.StyleParagraphProperties(), rPr ?? new W.StyleRunProperties())
            { Type = W.StyleValues.Paragraph, StyleId = id, Default = isDefault ? true : null };

        var styles = new W.Styles(new W.DocDefaults(
            new W.RunPropertiesDefault(new W.RunPropertiesBaseStyle
            {
                RunFonts = new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", EastAsia = "Calibri", ComplexScript = "Calibri" },
                FontSize = new W.FontSize { Val = "22" },
                FontSizeComplexScript = new W.FontSizeComplexScript { Val = "22" },
            }),
            new W.ParagraphPropertiesDefault(new W.ParagraphPropertiesBaseStyle
            {
                SpacingBetweenLines = new W.SpacingBetweenLines { After = "160", Line = "264", LineRule = W.LineSpacingRuleValues.Auto },
            })));

        var normal = Paragraph("Normal", "Normal", isDefault: true);
        normal.RemoveAllChildren<W.BasedOn>();
        normal.RemoveAllChildren<W.NextParagraphStyle>();
        styles.Append(normal);

        int[] sizes = [32, 28, 24, 22, 22, 22];
        for (var level = 1; level <= 6; level++)
            styles.Append(Paragraph($"Heading{level}", $"heading {level}",
                new W.StyleParagraphProperties
                {
                    KeepNext = new W.KeepNext(),
                    SpacingBetweenLines = new W.SpacingBetweenLines { Before = level == 1 ? "360" : "240", After = "80" },
                    OutlineLevel = new W.OutlineLevel { Val = level - 1 },
                },
                new W.StyleRunProperties
                {
                    Bold = new W.Bold(),
                    Italic = level >= 5 ? new W.Italic() : null,
                    Color = new W.Color { Val = "1F3864" },
                    FontSize = new W.FontSize { Val = sizes[level - 1].ToString(CultureInfo.InvariantCulture) },
                }));

        styles.Append(Paragraph("ListParagraph", "List Paragraph",
            new W.StyleParagraphProperties { SpacingBetweenLines = new W.SpacingBetweenLines { After = "60" }, ContextualSpacing = new W.ContextualSpacing() }));
        styles.Append(Paragraph("Quote", "Quote",
            new W.StyleParagraphProperties
            {
                ParagraphBorders = new W.ParagraphBorders(new W.LeftBorder { Val = W.BorderValues.Single, Size = 18, Space = 8, Color = "BFBFBF" }),
                Indentation = new W.Indentation { Left = "360" },
            },
            new W.StyleRunProperties { Italic = new W.Italic(), Color = new W.Color { Val = "595959" } }));
        styles.Append(Paragraph("Caption", "caption",
            new W.StyleParagraphProperties { Justification = new W.Justification { Val = W.JustificationValues.Center } },
            new W.StyleRunProperties { Italic = new W.Italic(), Color = new W.Color { Val = "595959" }, FontSize = new W.FontSize { Val = "20" } }));
        styles.Append(Paragraph("Code", "Code",
            new W.StyleParagraphProperties
            {
                Shading = new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = "F2F2F2" },
                SpacingBetweenLines = new W.SpacingBetweenLines { After = "0", Line = "240", LineRule = W.LineSpacingRuleValues.Auto },
            },
            new W.StyleRunProperties { RunFonts = new W.RunFonts { Ascii = "Consolas", HighAnsi = "Consolas" }, FontSize = new W.FontSize { Val = "20" } }));

        W.BorderType Line<T>() where T : W.BorderType, new() => new T { Val = W.BorderValues.Single, Size = 4, Space = 0, Color = "BFBFBF" };
        styles.Append(new W.Style(
            new W.StyleName { Val = "Table Grid" },
            new W.PrimaryStyle(),
            new W.StyleTableProperties(
                new W.TableBorders(Line<W.TopBorder>(), Line<W.LeftBorder>(), Line<W.BottomBorder>(), Line<W.RightBorder>(),
                    Line<W.InsideHorizontalBorder>(), Line<W.InsideVerticalBorder>()),
                new W.TableCellMarginDefault(
                    new W.TopMargin { Width = "60", Type = W.TableWidthUnitValues.Dxa },
                    new W.TableCellLeftMargin { Width = 108, Type = W.TableWidthValues.Dxa },
                    new W.BottomMargin { Width = "60", Type = W.TableWidthUnitValues.Dxa },
                    new W.TableCellRightMargin { Width = 108, Type = W.TableWidthValues.Dxa })))
        { Type = W.StyleValues.Table, StyleId = "TableGrid" });

        return styles;
    }

    private static W.Numbering DocxNumbering(List<int> numberedLists)
    {
        string[] bullets = ["•", "◦", "▪"];
        W.NumberFormatValues[] formats = [W.NumberFormatValues.Decimal, W.NumberFormatValues.LowerLetter, W.NumberFormatValues.LowerRoman];

        W.Level Level(int i, W.NumberFormatValues format, string text) => new(
            new W.StartNumberingValue { Val = 1 },
            new W.NumberingFormat { Val = format },
            new W.LevelText { Val = text },
            new W.LevelJustification { Val = W.LevelJustificationValues.Left },
            new W.PreviousParagraphProperties(new W.Indentation { Left = (720 + 360 * i).ToString(CultureInfo.InvariantCulture), Hanging = "360" }))
        { LevelIndex = i };

        var numbering = new W.Numbering(
            new W.AbstractNum(Enumerable.Range(0, 9).Select(i => Level(i, W.NumberFormatValues.Bullet, bullets[i % 3])))
            { AbstractNumberId = BulletAbstractId },
            new W.AbstractNum(Enumerable.Range(0, 9).Select(i => Level(i, formats[i % 3], $"%{i + 1}.")))
            { AbstractNumberId = DecimalAbstractId },
            new W.NumberingInstance(new W.AbstractNumId { Val = BulletAbstractId }) { NumberID = BulletNumId });

        // One instance per numbered list, each restarting at 1.
        foreach (var numId in numberedLists)
            numbering.Append(new W.NumberingInstance(
                new W.AbstractNumId { Val = DecimalAbstractId },
                new W.LevelOverride(new W.StartOverrideNumberingValue { Val = 1 }) { LevelIndex = 0 })
            { NumberID = numId });
        return numbering;
    }

    // ── Excel ───────────────────────────────────────────────────────────────

    private const uint HeaderStyle = 1, DateStyle = 2, PercentStyle = 3, ThousandsStyle = 4, DecimalStyle = 5, FirstCurrencyStyle = 6;
    private static readonly string[] CurrencySymbols = ["$", "€", "£"];

    /// <summary>Writes an .xlsx. A string cell that reads as a number, currency, percentage or ISO date is stored as one; one starting with = is a formula.</summary>
    public static void WriteXlsx(Stream stream, IReadOnlyList<XlsxSheet> sheets)
    {
        if (sheets.Count == 0) throw new ArgumentException("Give at least one sheet.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets)
        {
            if (string.IsNullOrWhiteSpace(sheet.Name) || sheet.Name.Length > 31 || sheet.Name.IndexOfAny(['[', ']', ':', '*', '?', '/', '\\']) >= 0)
                throw new ArgumentException($"Sheet name '{sheet.Name}' isn't allowed: 1-31 characters, none of [ ] : * ? / \\.");
            if (!names.Add(sheet.Name)) throw new ArgumentException($"Two sheets are named '{sheet.Name}'.");
        }

        using var doc = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook);
        var workbookPart = doc.AddWorkbookPart();
        workbookPart.Workbook = new S.Workbook();
        workbookPart.AddNewPart<WorkbookStylesPart>().Stylesheet = XlsxStylesheet();
        var sharedStrings = new List<string>();
        var sharedIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var sheetList = workbookPart.Workbook.AppendChild(new S.Sheets());
        var anyFormula = false;

        uint sheetId = 1;
        foreach (var sheet in sheets)
        {
            var worksheetPart = workbookPart.AddNewPart<WorksheetPart>();
            var data = new S.SheetData();
            var widths = new Dictionary<int, int>();
            var columnStyles = new Dictionary<int, uint>();
            var rows = sheet.Rows ?? [];
            var formats = (sheet.Formats ?? []).Select(f => ColumnFormat(f, sheet.Name)).ToList();

            for (var r = 0; r < rows.Count; r++)
            {
                var row = new S.Row { RowIndex = (uint)(r + 1) };
                var cells = rows[r] ?? [];
                for (var c = 0; c < cells.Count; c++)
                {
                    var header = sheet.Header && r == 0;
                    var format = c < formats.Count ? formats[c] : null;
                    int shown;
                    bool formula;
                    var cell = header || format != TextFormat
                        ? XlsxCell(cells[c], $"{ColumnName(c)}{r + 1}", sharedStrings, sharedIndex, out shown, out formula)
                        : XlsxTextCell(cells[c], $"{ColumnName(c)}{r + 1}", sharedStrings, sharedIndex, out shown, out formula);
                    if (cell is null) continue;
                    anyFormula |= formula;
                    if (header) cell.StyleIndex = HeaderStyle;
                    else if (format is { } columnStyle && columnStyle != TextFormat && cell.DataType is null && (formula || cell.StyleIndex is null))
                    {
                        cell.StyleIndex = columnStyle;
                        shown += 4;
                    }
                    // A total under a currency column reads as currency too.
                    else if (formula && columnStyles.TryGetValue(c, out var above)) cell.StyleIndex = above;
                    else if (cell.StyleIndex?.Value is { } style && style != DateStyle) columnStyles[c] = style;
                    widths[c] = Math.Max(widths.GetValueOrDefault(c), shown);
                    row.Append(cell);
                }
                data.Append(row);
            }

            // Printed, a sheet fits one page wide, on its side when it's wide.
            var worksheet = new S.Worksheet(new S.SheetProperties(new S.PageSetupProperties { FitToPage = true }));
            if (sheet.Header && rows.Count > 1)
                worksheet.Append(new S.SheetViews(new S.SheetView(
                    new S.Pane { VerticalSplit = 1D, TopLeftCell = "A2", ActivePane = S.PaneValues.BottomLeft, State = S.PaneStateValues.Frozen },
                    new S.Selection { Pane = S.PaneValues.BottomLeft })
                { WorkbookViewId = 0U }));
            if (widths.Count > 0)
                worksheet.Append(new S.Columns(widths.OrderBy(w => w.Key).Select(w => new S.Column
                {
                    Min = (uint)(w.Key + 1), Max = (uint)(w.Key + 1), CustomWidth = true,
                    Width = Math.Clamp(w.Value + 2, 8, 60),
                })));
            worksheet.Append(data);
            worksheet.Append(new S.PageMargins { Left = 0.5, Right = 0.5, Top = 0.75, Bottom = 0.75, Header = 0.3, Footer = 0.3 });
            worksheet.Append(new S.PageSetup
            {
                FitToWidth = 1U, FitToHeight = 0U,
                Orientation = widths.Values.Sum(w => Math.Clamp(w + 2, 8, 60)) > 100 ? S.OrientationValues.Landscape : S.OrientationValues.Portrait,
            });
            worksheetPart.Worksheet = worksheet;

            sheetList.Append(new S.Sheet { Id = workbookPart.GetIdOfPart(worksheetPart), SheetId = sheetId++, Name = sheet.Name });
        }

        if (sharedStrings.Count > 0)
            workbookPart.AddNewPart<SharedStringTablePart>().SharedStringTable = new S.SharedStringTable(
                sharedStrings.Select(s => new S.SharedStringItem(new S.Text(s) { Space = SpaceProcessingModeValues.Preserve })))
            { Count = (uint)sharedStrings.Count, UniqueCount = (uint)sharedStrings.Count };
        if (anyFormula)
            workbookPart.Workbook.Append(new S.CalculationProperties { FullCalculationOnLoad = true });
    }

    private static S.Cell? XlsxCell(JsonElement value, string reference, List<string> sharedStrings, Dictionary<string, int> sharedIndex,
        out int shown, out bool formula)
    {
        formula = false;
        shown = 0;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                shown = value.GetRawText().Length;
                return new S.Cell { CellReference = reference, CellValue = new S.CellValue(value.GetDouble().ToString("R", CultureInfo.InvariantCulture)) };
            case JsonValueKind.True or JsonValueKind.False:
                shown = 5;
                return new S.Cell { CellReference = reference, DataType = S.CellValues.Boolean, CellValue = new S.CellValue(value.GetBoolean() ? "1" : "0") };
            case JsonValueKind.String:
                break;
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return null;
            default:
                return StringCell(reference, value.GetRawText(), sharedStrings, sharedIndex, out shown);
        }

        var text = value.GetString() ?? string.Empty;
        if (text.Length == 0) return null;
        shown = text.Length;
        var trimmed = text.Trim();

        if (trimmed.Length > 1 && trimmed[0] == '=')
        {
            // The column shows the formula's result, not its text: size it for a number.
            formula = true;
            shown = 12;
            return new S.Cell { CellReference = reference, CellFormula = new S.CellFormula(trimmed[1..]) };
        }
        if (CurrencyRegex().Match(trimmed) is { Success: true } money && TryNumber(money.Groups["n"].Value, out var amount))
        {
            if (money.Groups["neg"].Success) amount = -amount;
            var style = FirstCurrencyStyle + (uint)Array.IndexOf(CurrencySymbols, money.Groups["sym"].Value);
            return NumberCell(reference, amount, style);
        }
        if (trimmed.EndsWith('%') && PlainNumberRegex().IsMatch(trimmed[..^1]) && TryNumber(trimmed[..^1], out var percent))
            return NumberCell(reference, percent / 100, PercentStyle);
        if (ThousandsRegex().IsMatch(trimmed) && TryNumber(trimmed, out var grouped))
            return NumberCell(reference, grouped, trimmed.Contains('.') ? DecimalStyle : ThousandsStyle);
        // A leading zero ("02134", "007") is an identifier, not a number.
        if (PlainNumberRegex().IsMatch(trimmed) && !LeadingZeroRegex().IsMatch(trimmed) && trimmed.Length <= 15 && TryNumber(trimmed, out var number))
            return NumberCell(reference, number, null);
        if (IsoDateRegex().IsMatch(trimmed) && DateTime.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return NumberCell(reference, date.ToOADate(), DateStyle);

        return StringCell(reference, text, sharedStrings, sharedIndex, out shown);
    }

    // "text" keeps a column's strings as typed: no numbers, dates or formulas read into them.
    private const uint TextFormat = uint.MaxValue;

    private static uint? ColumnFormat(string? name, string sheet)
    {
        var format = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (format.StartsWith("currency", StringComparison.Ordinal))
        {
            var symbol = format.Length > 8 ? format[8..].Trim(':', ' ').ToUpperInvariant() : "$";
            var index = Array.IndexOf(CurrencySymbols, symbol switch { "USD" => "$", "EUR" => "€", "GBP" => "£", _ => symbol });
            if (index >= 0) return FirstCurrencyStyle + (uint)index;
        }
        return format switch
        {
            "" or "general" => null,
            "number" => DecimalStyle,
            "integer" => ThousandsStyle,
            "percent" => PercentStyle,
            "date" => DateStyle,
            "text" => TextFormat,
            _ => throw new ArgumentException(
                $"Sheet '{sheet}': format '{name}' isn't one of general, number, integer, percent, date, text, currency (or currency:€, currency:£)."),
        };
    }

    private static S.Cell? XlsxTextCell(JsonElement value, string reference, List<string> sharedStrings, Dictionary<string, int> sharedIndex,
        out int shown, out bool formula)
    {
        formula = false;
        shown = 0;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText();
        return text.Length == 0 ? null : StringCell(reference, text, sharedStrings, sharedIndex, out shown);
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static S.Cell NumberCell(string reference, double value, uint? style) => new()
    {
        CellReference = reference,
        StyleIndex = style,
        CellValue = new S.CellValue(value.ToString("R", CultureInfo.InvariantCulture)),
    };

    private static S.Cell StringCell(string reference, string text, List<string> sharedStrings, Dictionary<string, int> sharedIndex, out int shown)
    {
        shown = text.Split('\n').Max(l => l.Length);
        if (!sharedIndex.TryGetValue(text, out var index))
        {
            index = sharedStrings.Count;
            sharedStrings.Add(text);
            sharedIndex[text] = index;
        }
        return new S.Cell { CellReference = reference, DataType = S.CellValues.SharedString, CellValue = new S.CellValue(index.ToString(CultureInfo.InvariantCulture)) };
    }

    internal static string ColumnName(int index)
    {
        var name = string.Empty;
        for (index++; index > 0; index = (index - 1) / 26)
            name = (char)('A' + (index - 1) % 26) + name;
        return name;
    }

    private static S.Stylesheet XlsxStylesheet()
    {
        var formats = new S.CellFormats(
            new S.CellFormat(),
            new S.CellFormat { FontId = 1, FillId = 2, ApplyFont = true, ApplyFill = true },
            new S.CellFormat { NumberFormatId = 14, ApplyNumberFormat = true },
            new S.CellFormat { NumberFormatId = 10, ApplyNumberFormat = true },
            new S.CellFormat { NumberFormatId = 3, ApplyNumberFormat = true },
            new S.CellFormat { NumberFormatId = 4, ApplyNumberFormat = true });
        var numberFormats = new S.NumberingFormats();
        for (var i = 0; i < CurrencySymbols.Length; i++)
        {
            numberFormats.Append(new S.NumberingFormat { NumberFormatId = (uint)(164 + i), FormatCode = $"\"{CurrencySymbols[i]}\"#,##0.00" });
            formats.Append(new S.CellFormat { NumberFormatId = (uint)(164 + i), ApplyNumberFormat = true });
        }
        numberFormats.Count = (uint)CurrencySymbols.Length;
        formats.Count = (uint)formats.ChildElements.Count;

        return new S.Stylesheet
        {
            NumberingFormats = numberFormats,
            Fonts = new S.Fonts(
                new S.Font(new S.FontSize { Val = 11 }, new S.FontName { Val = "Calibri" }),
                new S.Font(new S.Bold(), new S.FontSize { Val = 11 }, new S.FontName { Val = "Calibri" }))
            { Count = 2 },
            Fills = new S.Fills(
                new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
                new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 }),
                new S.Fill(new S.PatternFill(new S.ForegroundColor { Rgb = "FFD9E2F3" }) { PatternType = S.PatternValues.Solid }))
            { Count = 3 },
            Borders = new S.Borders(new S.Border()) { Count = 1 },
            CellStyleFormats = new S.CellStyleFormats(new S.CellFormat()) { Count = 1 },
            CellFormats = formats,
        };
    }

    // ── PowerPoint ──────────────────────────────────────────────────────────

    private const long SlideWidth = 12192000, SlideHeight = 6858000, Margin = 685800;
    private const string Ns =
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"";
    private const string EmptyTree =
        "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>" +
        "<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>";

    /// <summary>
    /// Writes a 16:9 .pptx: a title over a bulleted list (two leading spaces nest a bullet), a picture beside the bullets or under
    /// the title, or a title slide. <paramref name="images"/> holds each slide image's bytes by its source as written.
    /// </summary>
    public static void WritePptx(Stream stream, IReadOnlyList<PptxSlide> slides, IReadOnlyDictionary<string, byte[]>? images = null)
    {
        if (slides.Count == 0) throw new ArgumentException("Give at least one slide.");
        images ??= new Dictionary<string, byte[]>();
        var pictures = new Dictionary<string, (ImagePart Part, int Width, int Height)>(StringComparer.Ordinal);

        using var doc = PresentationDocument.Create(stream, PresentationDocumentType.Presentation);
        var presentationPart = doc.AddPresentationPart();
        var masterPart = presentationPart.AddNewPart<SlideMasterPart>("rIdMaster");
        var themePart = masterPart.AddNewPart<ThemePart>("rIdTheme");
        Feed(themePart, PptxTheme);
        var layoutPart = masterPart.AddNewPart<SlideLayoutPart>("rIdLayout");
        Feed(layoutPart,
            $"<p:sldLayout {Ns} type=\"blank\" preserve=\"1\"><p:cSld name=\"Blank\"><p:spTree>{EmptyTree}</p:spTree></p:cSld>" +
            "<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>");
        layoutPart.AddPart(masterPart, "rIdMaster");
        Feed(masterPart,
            $"<p:sldMaster {Ns}><p:cSld><p:spTree>{EmptyTree}</p:spTree></p:cSld>" +
            "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" " +
            "accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>" +
            "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rIdLayout\"/></p:sldLayoutIdLst></p:sldMaster>");
        presentationPart.AddPart(themePart, "rIdTheme");

        var slideIds = new StringBuilder();
        for (var i = 0; i < slides.Count; i++)
        {
            var slidePart = presentationPart.AddNewPart<SlidePart>($"rIdSlide{i + 1}");
            slidePart.AddPart(layoutPart, "rIdLayout");
            (int Width, int Height)? picture = null;
            if (!string.IsNullOrWhiteSpace(slides[i].Image))
            {
                var src = slides[i].Image!;
                if (!pictures.TryGetValue(src, out var embedded))
                {
                    if (!images.TryGetValue(src, out var bytes))
                        throw new ArgumentException($"Image '{src}' wasn't found.");
                    var (type, w, h) = ImageInfo(bytes, src);
                    var part = slidePart.AddImagePart(type, "rIdImage");
                    using (var data = new MemoryStream(bytes)) part.FeedData(data);
                    embedded = (part, w, h);
                    pictures[src] = embedded;
                }
                else
                {
                    slidePart.AddPart(embedded.Part, "rIdImage");
                }
                picture = (embedded.Width, embedded.Height);
            }
            Feed(slidePart, PptxSlideXml(slides[i], picture));
            slideIds.Append($"<p:sldId id=\"{256 + i}\" r:id=\"rIdSlide{i + 1}\"/>");
        }

        Feed(presentationPart,
            $"<p:presentation {Ns} saveSubsetFonts=\"1\">" +
            "<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rIdMaster\"/></p:sldMasterIdLst>" +
            $"<p:sldIdLst>{slideIds}</p:sldIdLst>" +
            $"<p:sldSz cx=\"{SlideWidth}\" cy=\"{SlideHeight}\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/></p:presentation>");
    }

    private const long ContentTop = 1600200, ColumnGap = 365760, CaptionHeight = 457200;

    private static string PptxSlideXml(PptxSlide slide, (int Width, int Height)? picture)
    {
        var bullets = (slide.Bullets ?? []).Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
        var shapes = new StringBuilder();
        var contentWidth = SlideWidth - 2 * Margin;
        var contentHeight = SlideHeight - ContentTop - Margin;
        var caption = !string.IsNullOrWhiteSpace(slide.Caption) ? slide.Caption.Trim()
            : bullets.Count == 0 && !string.IsNullOrWhiteSpace(slide.Subtitle) ? slide.Subtitle.Trim() : null;

        if (picture is { } image && bullets.Count == 0)
        {
            shapes.Append(TextBox(2, "Title", Margin, 457200, contentWidth, 1005840, "b",
                Para(slide.Title, 3600, bold: true, color: "1F2937", align: "l", major: true)));
            shapes.Append(PictureShape(3, slide, image, Margin, ContentTop, contentWidth, contentHeight - (caption is null ? 0 : CaptionHeight), caption));
        }
        else if (bullets.Count == 0)
        {
            shapes.Append(TextBox(2, "Title", Margin, 2286000, contentWidth, 1371600, "b",
                Para(slide.Title, 4400, bold: true, color: "1F2937", align: "ctr", major: true)));
            if (!string.IsNullOrWhiteSpace(slide.Subtitle))
                shapes.Append(TextBox(3, "Subtitle", Margin, 3771900, contentWidth, 914400, "t",
                    Para(slide.Subtitle, 2400, bold: false, color: "6B7280", align: "ctr", major: false)));
        }
        else
        {
            shapes.Append(TextBox(2, "Title", Margin, 457200, contentWidth, 1005840, "b",
                Para(slide.Title, 3600, bold: true, color: "1F2937", align: "l", major: true)));
            var size = bullets.Count <= 5 ? 2400 : bullets.Count <= 8 ? 2000 : 1600;
            var body = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(slide.Subtitle))
                body.Append(Para(slide.Subtitle, size, bold: false, color: "6B7280", align: "l", major: false));
            foreach (var bullet in bullets)
            {
                var leading = bullet.Length - bullet.TrimStart(' ', '\t').Length;
                var level = Math.Min(IndentLevel(bullet[..leading]), 4);
                var text = BulletPrefixRegex().Replace(bullet.Trim(), string.Empty);
                body.Append(BulletPara(text, level, level == 0 ? size : Math.Max(size - 400, 1400)));
            }
            var textWidth = picture is null ? contentWidth : (contentWidth - ColumnGap) / 2;
            shapes.Append(TextBox(3, "Content", Margin, ContentTop, textWidth, contentHeight, "t", body.ToString()));
            if (picture is { } beside)
                shapes.Append(PictureShape(4, slide, beside, Margin + textWidth + ColumnGap, ContentTop, contentWidth - textWidth - ColumnGap,
                    contentHeight - (caption is null ? 0 : CaptionHeight), caption, alignTop: true));
        }

        return $"<p:sld {Ns}><p:cSld><p:spTree>{EmptyTree}{shapes}</p:spTree></p:cSld>" +
               "<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>";
    }

    // The picture fits its box, keeping its shape, never larger than its own size; centered, or at the top beside bullets so it
    // lines up with them. A caption goes under it.
    private static string PictureShape(int id, PptxSlide slide, (int Width, int Height) image, long x, long y, long boxWidth, long boxHeight, string? caption, bool alignTop = false)
    {
        double naturalCx = image.Width * (double)EmuPerPixel, naturalCy = image.Height * (double)EmuPerPixel;
        var scale = Math.Min(1.0, Math.Min(boxWidth / naturalCx, boxHeight / naturalCy));
        long cx = (long)(naturalCx * scale), cy = (long)(naturalCy * scale);
        long left = x + (boxWidth - cx) / 2, top = alignTop ? y + 91440 : y + (boxHeight - cy) / 2;
        var description = SecurityElement.Escape(caption ?? Path.GetFileNameWithoutExtension(slide.Image ?? "picture"));

        var xml = new StringBuilder(
            $"<p:pic><p:nvPicPr><p:cNvPr id=\"{id}\" name=\"Picture {id}\" descr=\"{description}\"/>" +
            "<p:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>" +
            "<p:blipFill><a:blip r:embed=\"rIdImage\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>" +
            $"<p:spPr><a:xfrm><a:off x=\"{left}\" y=\"{top}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm>" +
            "<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr></p:pic>");
        if (caption is not null)
            xml.Append(TextBox(id + 1, "Caption", x, top + cy + 91440, boxWidth, CaptionHeight, "t",
                Para(caption, 1400, bold: false, color: "6B7280", align: "ctr", major: false)));
        return xml.ToString();
    }

    private static string TextBox(int id, string name, long x, long y, long cx, long cy, string anchor, string paragraphs) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{name}\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr>" +
        $"<p:spPr><a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>" +
        $"<p:txBody><a:bodyPr wrap=\"square\" anchor=\"{anchor}\"><a:normAutofit/></a:bodyPr><a:lstStyle/>{paragraphs}</p:txBody></p:sp>";

    private static string Para(string text, int size, bool bold, string color, string align, bool major) =>
        $"<a:p><a:pPr algn=\"{align}\"/>{Runs(text, size, bold, color, major)}</a:p>";

    private static string BulletPara(string text, int level, int size)
    {
        var marL = 342900 + level * 457200;
        var glyph = level % 2 == 0 ? "•" : "–";
        return $"<a:p><a:pPr marL=\"{marL}\" lvl=\"{level}\" indent=\"-285750\"><a:spcBef><a:spcPts val=\"{(level == 0 ? 1000 : 400)}\"/></a:spcBef>" +
               $"<a:buFont typeface=\"Arial\"/><a:buChar char=\"{glyph}\"/></a:pPr>{Runs(text, size, false, level == 0 ? "1F2937" : "374151", false)}</a:p>";
    }

    // **bold** inside slide text becomes a bold run; other Markdown is shown as typed.
    private static string Runs(string text, int size, bool bold, string color, bool major)
    {
        var sb = new StringBuilder();
        foreach (var (segment, style, _, _) in ParseInline(text, new Inline(Bold: bold)))
        {
            if (segment.Length == 0) continue;
            sb.Append($"<a:r><a:rPr lang=\"en-US\" sz=\"{size}\"{(style.Bold ? " b=\"1\"" : "")}{(style.Italic ? " i=\"1\"" : "")} dirty=\"0\">" +
                      $"<a:solidFill><a:srgbClr val=\"{color}\"/></a:solidFill><a:latin typeface=\"{(style.Code ? "Consolas" : major ? "+mj-lt" : "+mn-lt")}\"/></a:rPr>" +
                      $"<a:t>{SecurityElement.Escape(segment)}</a:t></a:r>");
        }
        return sb.Length > 0 ? sb.ToString() : $"<a:endParaRPr lang=\"en-US\" sz=\"{size}\" dirty=\"0\"/>";
    }

    private static void Feed(OpenXmlPart part, string xml)
    {
        using var stream = part.GetStream(FileMode.Create, FileAccess.Write);
        var bytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" + xml);
        stream.Write(bytes);
    }

    private static string PptxTheme
    {
        get
        {
            const string fill = "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>";
            const string line = "<a:ln w=\"6350\"><a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill></a:ln>";
            const string effect = "<a:effectStyle><a:effectLst/></a:effectStyle>";
            static string Rgb(string name, string rgb) => $"<a:{name}><a:srgbClr val=\"{rgb}\"/></a:{name}>";
            return
                "<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" name=\"fuseraft\"><a:themeElements>" +
                "<a:clrScheme name=\"fuseraft\">" +
                "<a:dk1><a:sysClr val=\"windowText\" lastClr=\"000000\"/></a:dk1><a:lt1><a:sysClr val=\"window\" lastClr=\"FFFFFF\"/></a:lt1>" +
                Rgb("dk2", "1F2937") + Rgb("lt2", "F3F4F6") + Rgb("accent1", "2563EB") + Rgb("accent2", "0D9488") + Rgb("accent3", "D97706") +
                Rgb("accent4", "7C3AED") + Rgb("accent5", "DB2777") + Rgb("accent6", "65A30D") + Rgb("hlink", "2563EB") + Rgb("folHlink", "7C3AED") +
                "</a:clrScheme>" +
                "<a:fontScheme name=\"fuseraft\">" +
                "<a:majorFont><a:latin typeface=\"Calibri Light\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:majorFont>" +
                "<a:minorFont><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:minorFont>" +
                "</a:fontScheme>" +
                "<a:fmtScheme name=\"fuseraft\">" +
                $"<a:fillStyleLst>{fill}{fill}{fill}</a:fillStyleLst><a:lnStyleLst>{line}{line}{line}</a:lnStyleLst>" +
                $"<a:effectStyleLst>{effect}{effect}{effect}</a:effectStyleLst><a:bgFillStyleLst>{fill}{fill}{fill}</a:bgFillStyleLst>" +
                "</a:fmtScheme></a:themeElements></a:theme>";
        }
    }

    // ── Previews (what an approval shows) ───────────────────────────────────

    /// <summary>The workbook as text, one pipe-delimited line per row, for an approval's diff.</summary>
    public static string PreviewXlsx(IReadOnlyList<XlsxSheet> sheets) =>
        string.Join("\n\n", sheets.Select(s =>
            $"=== Sheet: {s.Name} ===\n" +
            string.Join("\n", (s.Rows ?? []).Select(r => string.Join(" | ", (r ?? []).Select(c => c.ValueKind switch
            {
                JsonValueKind.String => c.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                _ => c.GetRawText(),
            }))))));

    /// <summary>The deck as text, one block per slide, for an approval's diff.</summary>
    public static string PreviewPptx(IReadOnlyList<PptxSlide> slides) =>
        string.Join("\n\n", slides.Select((s, i) =>
            $"=== Slide {i + 1} ===\n{s.Title}" +
            (string.IsNullOrWhiteSpace(s.Subtitle) ? "" : $"\n{s.Subtitle}") +
            (string.IsNullOrWhiteSpace(s.Image) ? "" : $"\n[image: {s.Image}{(string.IsNullOrWhiteSpace(s.Caption) ? "" : $" — {s.Caption}")}]") +
            string.Concat((s.Bullets ?? []).Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => $"\n{b.TrimEnd()}"))));

    [GeneratedRegex(@"^(#{1,6})\s+(.+)$")] private static partial Regex HeadingRegex();
    [GeneratedRegex(@"^(-{3,}|\*{3,}|_{3,})$")] private static partial Regex RuleRegex();
    [GeneratedRegex(@"^!\[(?<alt>[^\]]*)\]\((?<src>[^)\s]+)(?:\s+""(?<title>[^""]*)"")?\)(?:\{width=(?<width>\d+(?:\.\d+)?)(?<unit>%|in|cm)\})?$")] private static partial Regex ImageLineRegex();
    [GeneratedRegex(@"^(\s*)[-*+]\s+(.+)$")] private static partial Regex BulletRegex();
    [GeneratedRegex(@"^(\s*)\d+[.)]\s+(.+)$")] private static partial Regex NumberedRegex();
    [GeneratedRegex(@"^:?-{1,}:?$")] private static partial Regex TableSeparatorRegex();
    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\((?<src>[^)\s]+)(?:\s+""(?<title>[^""]*)"")?\)(?:\{width=(?<width>\d+(?:\.\d+)?)(?<unit>%|in|cm)\})?|\*\*(?<bold>.+?)\*\*|(?<![\w*])\*(?<italic>[^*\s](?:[^*]*[^*\s])?)\*(?![\w*])|(?<!\w)_(?<italic2>[^_\s](?:[^_]*[^_\s])?)_(?!\w)|`(?<code>[^`]+)`|\[(?<label>[^\]]+)\]\((?<url>[^)\s]+)\)")]
    private static partial Regex InlineRegex();
    [GeneratedRegex(@"^(?<neg>-)?(?<sym>[$€£])\s?(?<n>\d{1,3}(,\d{3})*(\.\d+)?|\d+(\.\d+)?)$")] private static partial Regex CurrencyRegex();
    [GeneratedRegex(@"^-?\d{1,3}(,\d{3})+(\.\d+)?$")] private static partial Regex ThousandsRegex();
    [GeneratedRegex(@"^-?\d+(\.\d+)?$")] private static partial Regex PlainNumberRegex();
    [GeneratedRegex(@"^-?0\d")] private static partial Regex LeadingZeroRegex();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")] private static partial Regex IsoDateRegex();
    [GeneratedRegex(@"^([-*+]|\d+[.)])\s+")] private static partial Regex BulletPrefixRegex();
}
