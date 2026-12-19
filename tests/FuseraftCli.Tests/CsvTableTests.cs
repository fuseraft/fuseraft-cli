using System.Text;
using fuseraft.Infrastructure.Util;

namespace FuseraftCli.Tests;

public sealed class CsvTableTests
{
    [Fact]
    public void Parse_KeepsQuotedDelimitersQuotesAndLineBreaks()
    {
        var rows = CsvTable.Parse("a,b\r\n\"x, y\",\"say \"\"hi\"\"\nthere\"\n\n3,\n", ',');

        Assert.Equal(3, rows.Count);
        Assert.Equal(["x, y", "say \"hi\"\nthere"], rows[1]);
        Assert.Equal(["3", ""], rows[2]);
    }

    [Theory]
    [InlineData("a,b,c\n1,2,3\n", ',')]
    [InlineData("Name;Betrag\nMüller;1.234,50\nGarcía;99,00\n", ';')]
    [InlineData("a\tb\n1\t2\n", '\t')]
    [InlineData("a|b|c\n\"1,5\"|2|3\n", '|')]
    public void SniffDelimiter_PicksTheOneEveryLineSplitsOnTheSame(string text, char expected) =>
        Assert.Equal(expected, CsvTable.SniffDelimiter(text));

    [Fact]
    public void Read_FallsBackToWindows1252_WhenTheFileIsNotUtf8()
    {
        var path = Path.Combine(Path.GetTempPath(), $"csv-{Guid.NewGuid():N}.csv");
        File.WriteAllBytes(path, CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes("Stadt;Betrag\nKöln;5 €\n"));
        try
        {
            Assert.Equal(["Köln", "5 €"], CsvTable.Read(path)[1]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Format_ShowsARangeOfRowsOnOneLineEach()
    {
        List<List<string>> rows = [["h1", "h2"], ["a", "b\nc"], ["d", "e"]];

        Assert.Equal("a | b c", CsvTable.Format(rows, start: 2, max: 1));
        Assert.Equal("h1 | h2\na | b c\nd | e", CsvTable.Format(rows, start: 1, max: 0));
    }
}
