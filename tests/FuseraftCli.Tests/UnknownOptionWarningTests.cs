using fuseraft.Cli;
using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class UnknownOptionWarningTests
{
    [Fact]
    public void MisspeltOption_NamesTheOptionMeant() =>
        Assert.Contains("--modle: did you mean --model?", UnknownOptionWarning.Warnings(["--modle"], typeof(ReplSettings)).Single());

    [Fact]
    public void UnknownOption_WithNothingClose_PointsAtHelp() =>
        Assert.Contains("--banana. See --help", UnknownOptionWarning.Warnings(["--banana"], typeof(ReplSettings)).Single());

    [Fact]
    public void ShortOption_WithoutDashes_GetsOne() =>
        Assert.Contains("option -z", UnknownOptionWarning.Warnings(["z"], typeof(ReplSettings)).Single());
}
