using System.IO.Compression;
using fuseraft.Infrastructure.Util;

namespace FuseraftCli.Tests;

public sealed class OpenDocumentReaderTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fuseraft-odf-");

    public void Dispose() => _dir.Delete(recursive: true);

    private const string Ns =
        "xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\" " +
        "xmlns:table=\"urn:oasis:names:tc:opendocument:xmlns:table:1.0\" xmlns:draw=\"urn:oasis:names:tc:opendocument:xmlns:drawing:1.0\" " +
        "xmlns:svg=\"urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0\" xmlns:presentation=\"urn:oasis:names:tc:opendocument:xmlns:presentation:1.0\"";

    internal static string Save(string dir, string name, string body)
    {
        var path = Path.Combine(dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("content.xml").Open());
        writer.Write($"<?xml version=\"1.0\"?><office:document-content {Ns}><office:body>{body}</office:body></office:document-content>");
        return path;
    }

    [Fact]
    public void Odt_GivesHeadingsParagraphsListsTablesAndPictures()
    {
        var path = Save(_dir.FullName, "notes.odt",
            "<office:text><text:h>Plan</text:h><text:p>Book<text:s text:c=\"2\"/>the <text:span>room</text:span>.<text:note><text:note-body><text:p>fn</text:p></text:note-body></text:note></text:p>" +
            "<text:list><text:list-item><text:p>One</text:p><text:list><text:list-item><text:p>Nested</text:p></text:list-item></text:list></text:list-item></text:list>" +
            "<table:table><table:table-row><table:table-cell><text:p>A</text:p></table:table-cell><table:table-cell table:number-columns-repeated=\"2\"><text:p>B</text:p></table:table-cell></table:table-row></table:table>" +
            "<text:p><draw:frame draw:name=\"Image1\"><draw:image/><svg:title>Sales chart</svg:title></draw:frame></text:p></office:text>");

        var (text, info) = OpenDocumentReader.Extract(path);

        Assert.Equal("# Plan\nBook  the room.\n- One\n  - Nested\nA | B | B\n[image: Sales chart]", text.ReplaceLineEndings("\n"));
        Assert.Contains("1 image(s)", info);
    }

    [Fact]
    public void Ods_GivesEachSheet_AndSkipsTheEmptyRowsThatFillAGrid()
    {
        var path = Save(_dir.FullName, "budget.ods",
            "<office:spreadsheet><table:table table:name=\"Q3\"><table:table-row><table:table-cell><text:p>Item</text:p></table:table-cell><table:table-cell><text:p>Cost</text:p></table:table-cell></table:table-row>" +
            "<table:table-row><table:table-cell><text:p>Hotel</text:p></table:table-cell><table:table-cell office:value-type=\"currency\"><text:p>$219.00</text:p></table:table-cell><table:table-cell table:number-columns-repeated=\"16000\"/></table:table-row>" +
            "<table:table-row table:number-rows-repeated=\"1048000\"><table:table-cell table:number-columns-repeated=\"1024\"/></table:table-row></table:table>" +
            "<table:table table:name=\"Empty\"/></office:spreadsheet>");

        var (text, info) = OpenDocumentReader.Extract(path);

        Assert.Equal("=== Sheet: Q3 ===\nItem | Cost\nHotel | $219.00\n\n=== Sheet: Empty ===", text.ReplaceLineEndings("\n"));
        Assert.Equal("ODS — 2 sheet(s)", info);
    }

    [Fact]
    public void Odp_GivesEachSlidesTextFromFramesAndShapes_WithoutSpeakerNotes()
    {
        var path = Save(_dir.FullName, "deck.odp",
            "<office:presentation><draw:page><draw:frame><draw:text-box><text:p>Q3 review</text:p></draw:text-box></draw:frame>" +
            "<draw:custom-shape><text:p>Revenue up 18%</text:p></draw:custom-shape><draw:frame draw:name=\"Chart\"><draw:image/></draw:frame>" +
            "<presentation:notes><draw:frame><draw:text-box><text:p>say thanks</text:p></draw:text-box></draw:frame></presentation:notes></draw:page>" +
            "<draw:page/></office:presentation>");

        var (text, info) = OpenDocumentReader.Extract(path);

        Assert.Equal("--- Slide 1 ---\nQ3 review\nRevenue up 18%\n[image: Chart]\n\n--- Slide 2 ---", text.ReplaceLineEndings("\n"));
        Assert.Equal("ODP — 2 slide(s), 1 image(s)", info);
    }

    [Fact]
    public void AFileWithoutContent_IsAnError()
    {
        var path = Path.Combine(_dir.FullName, "empty.odt");
        using (ZipFile.Open(path, ZipArchiveMode.Create)) { }

        Assert.Contains("isn't an OpenDocument file", Assert.Throws<InvalidDataException>(() => OpenDocumentReader.Extract(path)).Message);
    }

    [Fact]
    public void ADocumentType_IsNotRead()
    {
        var path = Path.Combine(_dir.FullName, "xxe.odt");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        using (var w = new StreamWriter(zip.CreateEntry("content.xml").Open()))
            w.Write("<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>");

        Assert.ThrowsAny<System.Xml.XmlException>(() => OpenDocumentReader.Extract(path));
    }
}
