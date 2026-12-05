using fuseraft.Infrastructure.Tools;

namespace FuseraftCli.Tests;

public sealed class ToolResultOutlineTests
{
    [Fact]
    public void Log_ShowsEdgesAndErrors()
    {
        var lines = Enumerable.Range(1, 200).Select(i => $"step {i} ok").ToList();
        lines[119] = "src/Foo.cs(12,5): error CS1002: ; expected";
        lines[149] = "warning: deprecated API";
        var outline = ToolResultOutline.Build(string.Join("\n", lines));

        Assert.Contains("Outline: 200 lines", outline);
        Assert.Contains("1: step 1 ok", outline);
        Assert.Contains("200: step 200 ok", outline);
        Assert.Contains("Errors and warnings (2 lines)", outline);
        Assert.Contains("120: src/Foo.cs(12,5): error CS1002", outline);
    }

    [Fact]
    public void GroupedSearch_CountsMatchesByFile()
    {
        var content = "[RESULTS] 5 match(es) in 2 file(s)\n\n/src/A.cs\n  L1: error a\n  L2: b\n  L3: c\n/src/B.cs\n  L9: d\n  L10: e";
        var outline = ToolResultOutline.Build(content);

        Assert.Contains("Matches by file (2 files)", outline);
        Assert.Contains("/src/A.cs — 3", outline);
        Assert.Contains("/src/B.cs — 2", outline);
        // Every line of a search is a match for the query, so "error" in one isn't a finding.
        Assert.DoesNotContain("Errors and warnings", outline);
    }

    [Fact]
    public void InlineSearch_CountsMatchesByFile_IncludingWindowsPaths()
    {
        var content = "C:\\src\\A.cs:L1  x\nC:\\src\\A.cs:L4  y\n/src/B.cs:L2  z";
        var outline = ToolResultOutline.Build(content);
        Assert.Contains("C:\\src\\A.cs — 2", outline);
        Assert.Contains("/src/B.cs — 1", outline);
    }

    [Fact]
    public void JsonObject_ListsKeys()
    {
        var outline = ToolResultOutline.Build("{\"items\": [1,2,3], \"meta\": {\"a\": 1}, \"name\": \"x\"}");
        Assert.Contains("JSON: an object with 3 keys: items [3], meta {…}, name", outline);
    }

    [Fact]
    public void JsonArray_DescribesItems()
    {
        var outline = ToolResultOutline.Build("[{\"id\": 1, \"title\": \"a\"}, {\"id\": 2, \"title\": \"b\"}]");
        Assert.Contains("JSON: an array of 2 items, each with keys like id, title", outline);
    }

    [Fact]
    public void Outline_IsCapped()
    {
        var content = string.Join("\n", Enumerable.Range(0, 500).Select(i => $"error {i}: " + new string('x', 300)));
        Assert.True(ToolResultOutline.Build(content).Length <= ToolResultOutline.MaxChars + 10);
    }

    [Fact]
    public void Empty_IsEmpty() => Assert.Equal("", ToolResultOutline.Build(""));
}
