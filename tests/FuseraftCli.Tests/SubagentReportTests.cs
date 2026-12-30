using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class SubagentReportTests
{
    [Fact]
    public async Task APlainTerminal_HoldsTheReport_UntilItEnds()
    {
        var report = new SubagentReport(jsonMode: false, "exploring…", null, holds: true);
        await report.ChunkAsync("## Totals\n", CancellationToken.None);
        await report.ChunkAsync("- `line_total`", CancellationToken.None);

        Assert.Equal("## Totals\n- `line_total`", report.Held);
        Assert.True(await report.EndAsync());
        Assert.Empty(report.Held);
    }

    [Fact]
    public async Task NothingButWhitespace_IsNoOutput()
    {
        var report = new SubagentReport(jsonMode: false, "locating…", null, holds: true);
        await report.ChunkAsync("\n  ", CancellationToken.None);
        Assert.False(await report.EndAsync());
    }

    [Fact]
    public async Task NoChunks_IsNoOutput() =>
        Assert.False(await new SubagentReport(jsonMode: false, "delegating…", null, holds: true).EndAsync());
}
