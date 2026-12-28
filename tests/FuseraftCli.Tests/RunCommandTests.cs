using fuseraft.Cli.Commands;

namespace FuseraftCli.Tests;

public sealed class RunCommandTests
{
    [Theory]
    [InlineData("aaaa", "bbbb", true)]
    [InlineData("aaaa", "aaaa", false)]
    [InlineData(null, "bbbb", false)]   // a session from before the digest was kept
    [InlineData("aaaa", null, false)]   // the team file can't be read now
    public void TeamChanged_OnlyWhenBothDigestsAreKnownAndDiffer(string? was, string? now, bool changed) =>
        Assert.Equal(changed, RunCommand.TeamChanged(was, now));
}
