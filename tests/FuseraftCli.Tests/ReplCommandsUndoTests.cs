using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplCommandsUndoTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "proj");

    [Fact]
    public void ShownPath_InsideTheWorkspace_IsRelative() =>
        Assert.Equal(Path.Combine("src", "a.py"), ReplCommands.ShownPath(Path.Combine(Root, "src", "a.py"), Root));

    [Fact]
    public void ShownPath_OutsideTheWorkspace_IsWhole()
    {
        var outside = Path.Combine(Path.GetTempPath(), "other", "b.py");
        Assert.Equal(outside, ReplCommands.ShownPath(outside, Root));
    }
}
