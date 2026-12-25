using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

public class GateReportTests
{
    [Fact]
    public void A_report_keeps_quotes_as_written_and_reads_back()
    {
        var report = new GateReport { Item = "w1a2b3c", Bot = "builder", Team = "build", Task = "Return {\"error\":\"too large\"} for <17 KB>", Outcome = "complete" };

        var json = report.ToJson();

        Assert.Contains("{\\\"error\\\"", json);
        Assert.Contains("<17 KB>", json);
        Assert.DoesNotContain("\\u0022", json);
        Assert.Equal(report.Task, GateReport.Parse(json)!.Task);
    }
}
