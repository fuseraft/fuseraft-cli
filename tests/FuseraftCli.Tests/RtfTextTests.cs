using System.Text;
using fuseraft.Infrastructure.Util;

namespace FuseraftCli.Tests;

public sealed class RtfTextTests
{
    [Fact]
    public void Convert_KeepsTextParagraphsAndCharacters_DropsFontsAndPictures()
    {
        const string rtf = @"{\rtf1\ansi\ansicpg1252{\fonttbl{\f0 Arial;}}{\colortbl;\red0\green0\blue0;}" +
                           @"{\*\generator Writer;}\pard\b Total\b0 : \'80 48\par Caf\'e9 \u8212? done\tab x\par" +
                           @"{\pict\pngblip 89504e47}\par {\field{\*\fldinst HYPERLINK ""x""}{\fldrslt link}}}";

        var text = RtfText.Convert(rtf);

        Assert.Equal("Total: € 48\nCafé — done\tx\n[image]\nlink", text);
    }

    [Fact]
    public void Convert_TableCellsAreSeparated()
    {
        Assert.Equal("a | b |", RtfText.Convert(@"{\rtf1 \trowd a\cell b\cell\row}"));
    }

    [Fact]
    public void Convert_OutlookHtmlInRtf_GivesTheHtmlsText()
    {
        const string rtf = @"{\rtf1\ansi\fromhtml1{\*\htmltag19 <html>}{\*\htmltag50 <body>}\htmlrtf {\b hidden}\htmlrtf0 " +
                           @"{\*\htmltag84 <p>}Hello \'e9t\'e9{\*\htmltag84 </p>}\htmlrtf \par\htmlrtf0{\*\htmltag58 </body></html>}}";

        Assert.Equal("Hello été", RtfText.Convert(rtf));
    }

    // The two examples in MS-OXRTFCP section 3.1.
    [Theory]
    [InlineData("2d0000002b0000004c5a4675f1c5c7a703000a007263706731323542320af32068656c09002062770 5b06c647d0a800fa0", "{\\rtf1\\ansi\\ansicpg1252\\pard hello world}\r\n")]
    [InlineData("1a0000001c0000004c5a4675e2d44b51410004205758595a0d6e7d010eb0", "{\\rtf1 WXYZWXYZWXYZWXYZWXYZ}")]
    public void Decompress_MatchesTheSpecificationsExamples(string hex, string expected) =>
        Assert.Equal(expected, Encoding.ASCII.GetString(RtfText.Decompress(Convert.FromHexString(hex.Replace(" ", "")))));

    [Fact]
    public void Decompress_StoredUncompressed_IsReturnedAsIs()
    {
        var body = Encoding.ASCII.GetBytes("{\\rtf1 plain}");
        byte[] data = [.. BitConverter.GetBytes(body.Length + 12), .. BitConverter.GetBytes(body.Length), .. "MELA"u8, 0, 0, 0, 0, .. body];

        Assert.Equal("{\\rtf1 plain}", Encoding.ASCII.GetString(RtfText.Decompress(data)));
    }

    [Fact]
    public void Decompress_RejectsAnUnknownType() =>
        Assert.Contains("unknown type", Assert.Throws<InvalidDataException>(() => RtfText.Decompress(new byte[20])).Message);
}
