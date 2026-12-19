using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace fuseraft.Infrastructure.Util;

/// <summary>Reads the text of OpenDocument files (LibreOffice and others): .odt documents, .ods spreadsheets and .odp presentations.</summary>
public static class OpenDocumentReader
{
    private static readonly XNamespace Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace Svg = "urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0";
    private static readonly XNamespace PresentationNs = "urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";

    private const long MaxContentBytes = 64L * 1024 * 1024;
    private const int MaxRepeat = 1000;

    /// <summary>The text of <paramref name="path"/> and a short info line, like the other documents.</summary>
    public static (string Text, string Info) Extract(string path)
    {
        var body = Load(path).Root?.Element(Office + "body")
            ?? throw new InvalidDataException("The file has no document body.");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".ods" => Spreadsheet(body),
            ".odp" => Presentation(body),
            _ => Document(body),
        };
    }

    private static XDocument Load(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("content.xml") ?? throw new InvalidDataException("The file has no content.xml: it isn't an OpenDocument file.");
        if (entry.Length > MaxContentBytes) throw new InvalidDataException("The document's content is too large to read.");
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    private static (string, string) Document(XElement body)
    {
        var sb = new StringBuilder();
        var images = 0;
        Blocks(body.Element(Office + "text") ?? body, sb, ref images, listDepth: 0);
        var text = sb.ToString().Trim();
        var words = text.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
        return (text, $"ODT — ~{words:N0} word(s){(images > 0 ? $", {images} image(s)" : "")}");
    }

    private static void Blocks(XElement parent, StringBuilder sb, ref int images, int listDepth)
    {
        foreach (var e in parent.Elements())
        {
            if (e.Name == Text + "h" || e.Name == Text + "p")
            {
                var line = Inline(e, ref images);
                if (line.Trim().Length == 0) continue;
                var prefix = listDepth > 0 ? new string(' ', (listDepth - 1) * 2) + "- " : e.Name == Text + "h" ? "# " : "";
                sb.Append(prefix).AppendLine(line.Trim());
            }
            else if (e.Name == Text + "list")
            {
                foreach (var item in e.Elements(Text + "list-item")) Blocks(item, sb, ref images, listDepth + 1);
            }
            else if (e.Name == Table + "table")
            {
                foreach (var row in Rows(e)) sb.AppendLine(string.Join(" | ", row));
            }
            else if (e.Name == Text + "section" || e.Name == Text + "list-item" || e.Name == Text + "list-header")
            {
                Blocks(e, sb, ref images, listDepth);
            }
        }
    }

    private static string Inline(XElement e, ref int images)
    {
        var sb = new StringBuilder();
        foreach (var node in e.Nodes())
        {
            if (node is XText t) sb.Append(t.Value);
            else if (node is XElement child)
            {
                if (child.Name == Text + "s") sb.Append(' ', Math.Min(int.TryParse((string?)child.Attribute(Text + "c"), out var n) ? n : 1, 100));
                else if (child.Name == Text + "tab") sb.Append('\t');
                else if (child.Name == Text + "line-break") sb.Append('\n');
                else if (child.Name == Text + "note") continue;
                else if (child.Name == Draw + "frame" && child.Element(Draw + "image") is not null)
                {
                    images++;
                    var name = (string?)child.Element(Svg + "title") ?? (string?)child.Element(Svg + "desc") ?? (string?)child.Attribute(Draw + "name") ?? "picture";
                    sb.Append($" [image: {name.Trim()}]");
                }
                else sb.Append(Inline(child, ref images));
            }
        }
        return sb.ToString();
    }

    private static IEnumerable<List<string>> Rows(XElement table)
    {
        var images = 0;
        foreach (var row in table.Descendants(Table + "table-row"))
        {
            var cells = new List<string>();
            foreach (var cell in row.Elements().Where(c => c.Name == Table + "table-cell" || c.Name == Table + "covered-table-cell"))
            {
                var value = string.Join(" ", cell.Elements(Text + "p").Select(p => Inline(p, ref images).Trim()));
                var repeat = int.TryParse((string?)cell.Attribute(Table + "number-columns-repeated"), out var r) ? Math.Clamp(r, 1, MaxRepeat) : 1;
                for (var k = 0; k < repeat; k++) cells.Add(value);
            }
            while (cells.Count > 0 && cells[^1].Length == 0) cells.RemoveAt(cells.Count - 1);
            if (cells.Count == 0) continue;
            var rowRepeat = int.TryParse((string?)row.Attribute(Table + "number-rows-repeated"), out var rr) ? Math.Clamp(rr, 1, MaxRepeat) : 1;
            for (var k = 0; k < rowRepeat; k++) yield return cells;
        }
    }

    private static (string, string) Spreadsheet(XElement body)
    {
        var sb = new StringBuilder();
        var sheets = body.Element(Office + "spreadsheet")?.Elements(Table + "table").ToList() ?? [];
        foreach (var sheet in sheets)
        {
            sb.AppendLine($"=== Sheet: {(string?)sheet.Attribute(Table + "name")} ===");
            foreach (var row in Rows(sheet)) sb.AppendLine(string.Join(" | ", row));
            sb.AppendLine();
        }
        return (sb.ToString().Trim(), $"ODS — {sheets.Count} sheet(s)");
    }

    private static (string, string) Presentation(XElement body)
    {
        var sb = new StringBuilder();
        var images = 0;
        var pages = body.Element(Office + "presentation")?.Elements(Draw + "page").ToList() ?? [];
        for (var i = 0; i < pages.Count; i++)
        {
            sb.AppendLine($"--- Slide {i + 1} ---");
            // Text sits in frames and in shapes alike; speaker notes are left out.
            foreach (var e in pages[i].Descendants())
            {
                if (e.Ancestors(PresentationNs + "notes").Any()) continue;
                if (e.Name == Draw + "frame" && e.Element(Draw + "image") is not null && e.Element(Draw + "text-box") is null)
                {
                    images++;
                    sb.AppendLine($"[image: {((string?)e.Element(Svg + "title") ?? (string?)e.Element(Svg + "desc") ?? (string?)e.Attribute(Draw + "name") ?? "picture").Trim()}]");
                }
                else if ((e.Name == Text + "p" || e.Name == Text + "h") && !e.Ancestors(Text + "p").Any())
                {
                    var line = Inline(e, ref images).Trim();
                    if (line.Length > 0) sb.AppendLine(line);
                }
            }
            sb.AppendLine();
        }
        return (sb.ToString().Trim(), $"ODP — {pages.Count} slide(s){(images > 0 ? $", {images} image(s)" : "")}");
    }
}
