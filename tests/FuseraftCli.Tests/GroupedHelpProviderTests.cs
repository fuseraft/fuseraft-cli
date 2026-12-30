using fuseraft.Cli;

namespace FuseraftCli.Tests;

public sealed class GroupedHelpProviderTests
{
    [Fact]
    public void EachCommand_IsInOneGroup()
    {
        var names = GroupedHelpProvider.Groups.SelectMany(g => g.Commands).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void TheReference_ListsTheSameGroups()
    {
        var reference = File.ReadAllText(Path.Combine(BuiltinTemplatesTests.RepoRoot(), "docs", "cli-reference.md"));
        foreach (var (title, _, commands) in GroupedHelpProvider.Groups)
        {
            var row = reference.Split('\n').FirstOrDefault(l => l.StartsWith($"| {title} |"));
            Assert.NotNull(row);
            Assert.All(commands, c => Assert.Contains($"`{c}`", row));
        }
    }
}
