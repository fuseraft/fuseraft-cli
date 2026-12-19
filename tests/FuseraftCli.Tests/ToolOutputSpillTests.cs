using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Infrastructure.Tools;

namespace FuseraftCli.Tests;

/// <summary>A search that hits its limit saves every match it found, when its call runs through the offload filter.</summary>
public sealed class ToolOutputSpillTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft_spill_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _artifacts;

    public ToolOutputSpillTests()
    {
        _artifacts = Path.Combine(_root, "artifacts");
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllLines(Path.Combine(_root, "src", "a.txt"), Enumerable.Range(0, 150).Select(i => $"needle {i}"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private async Task<string> SearchAsync(ToolResultArtifactStore? store, int maxResults)
    {
        var search = AIFunctionFactory.Create(new SearchPlugin().SearchContent, "search_content");
        AIFunction tool = store is null ? search : new ToolResultOffloadFilter(search, store);
        var result = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["query"] = "needle", ["directory"] = Path.Combine(_root, "src"), ["maxResults"] = maxResults,
        }));
        return fuseraft.Core.ToolResultText.ToStringOrDefault(result);
    }

    [Fact]
    public async Task OverTheLimit_SavesEveryMatch()
    {
        var text = await SearchAsync(new ToolResultArtifactStore(_artifacts), maxResults: 100);

        Assert.Contains("[RESULTS] 100 match(es)", text);
        Assert.Contains("showing the first 100 of 150; all 150 are saved at", text);
        Assert.DoesNotContain("needle 120", text);
        var saved = File.ReadAllText(Assert.Single(Directory.GetFiles(_artifacts, "*.txt")));
        Assert.Contains("needle 149", saved);
    }

    [Fact]
    public async Task ExactlyAtTheLimit_SaysNothingIsMissing()
    {
        var text = await SearchAsync(new ToolResultArtifactStore(_artifacts), maxResults: 150);
        Assert.DoesNotContain("limit reached", text);
        Assert.DoesNotContain("saved at", text);
    }

    [Fact]
    public async Task WithoutAStore_KeepsTheOldAdvice()
    {
        var text = await SearchAsync(store: null, maxResults: 100);
        Assert.Contains("limit reached — increase maxResults", text);
    }

    [Fact]
    public async Task StoreWithoutADirectory_KeepsTheOldAdvice()
    {
        var text = await SearchAsync(new ToolResultArtifactStore(artifactsDir: null), maxResults: 100);
        Assert.Contains("limit reached — increase maxResults", text);
    }

    [Fact]
    public void ScanLimit_IsBounded()
    {
        ToolOutputSpill.Current = new ToolResultArtifactStore(_artifacts);
        try
        {
            Assert.Equal(2_000, ToolOutputSpill.ScanLimit(100));
            Assert.Equal(ToolOutputSpill.MaxScanResults, ToolOutputSpill.ScanLimit(5_000));
            Assert.Equal(20_000, ToolOutputSpill.ScanLimit(20_000));
        }
        finally { ToolOutputSpill.Current = null; }
    }
}
