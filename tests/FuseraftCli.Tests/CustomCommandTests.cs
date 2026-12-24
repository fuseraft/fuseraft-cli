using fuseraft.Core.Commands;

namespace FuseraftCli.Tests;

public class CustomCommandTests
{
    private static CustomCommand Cmd(string body) => new("c", null, null, body, "project", "/x/c.md");

    [Fact]
    public void Expand_ReplacesArguments() =>
        Assert.Equal("Fix issue 123 now", Cmd("Fix issue $ARGUMENTS now").Expand(" 123 "));

    [Fact]
    public void Expand_ReplacesPositionals_WithQuotesGrouping() =>
        Assert.Equal("from a b to c", Cmd("from $1 to $2$3").Expand("\"a b\" c"));

    [Fact]
    public void Expand_MissingPositional_IsEmpty() =>
        Assert.Equal("x  y", Cmd("x $2 y").Expand("one"));

    [Fact]
    public void Expand_NoPlaceholder_AppendsArguments() =>
        Assert.Equal("Review the diff.\n\nARGUMENTS: focus on tests", Cmd("Review the diff.").Expand("focus on tests"));

    [Fact]
    public void Expand_NoPlaceholderNoArguments_IsBody() =>
        Assert.Equal("Review the diff.", Cmd("Review the diff.").Expand(""));

    [Fact]
    public void Expand_DoesNotTreatTenAsPositional() =>
        Assert.Equal("$10 a", Cmd("$10 $1").Expand("a"));

    [Fact]
    public void SplitArguments_HandlesQuotes() =>
        Assert.Equal(["a", "b c", "d"], CustomCommand.SplitArguments("a 'b c'  d"));
}

public class CustomCommandLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fuseraft-cmds-" + Guid.NewGuid().ToString("N"));
    private readonly string _project;
    private readonly string _user;

    public CustomCommandLoaderTests()
    {
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        _user    = Directory.CreateDirectory(Path.Combine(_root, "user")).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private CustomCommandLoadResult Load(params string[] builtIns) =>
        CustomCommandLoader.Load([(_project, "project"), (_user, "user")], new HashSet<string>(builtIns, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void ReadsFrontmatterAndBody()
    {
        File.WriteAllText(Path.Combine(_project, "fix-issue.md"),
            "---\ndescription: Fix a GitHub issue\nargument-hint: <number>\n---\nFix issue $ARGUMENTS.\n");

        var cmd = Assert.Single(Load().Commands);
        Assert.Equal("fix-issue", cmd.Name);
        Assert.Equal("Fix a GitHub issue", cmd.Description);
        Assert.Equal("<number>", cmd.ArgumentHint);
        Assert.Equal("Fix issue $ARGUMENTS.", cmd.Body);
        Assert.Equal("project", cmd.Scope);
    }

    [Fact]
    public void NoFrontmatter_DescriptionIsFirstLine()
    {
        File.WriteAllText(Path.Combine(_user, "standup.md"), "# Summarize yesterday's commits\nUse git log.");
        Assert.Equal("Summarize yesterday's commits", Assert.Single(Load().Commands).Description);
    }

    [Fact]
    public void ProjectWinsOverUser()
    {
        File.WriteAllText(Path.Combine(_project, "review.md"), "project prompt");
        File.WriteAllText(Path.Combine(_user, "review.md"), "user prompt");

        var result = Load();
        Assert.Equal("project prompt", Assert.Single(result.Commands).Body);
        Assert.Contains(result.Problems, p => p.Contains("shadowed"));
    }

    [Fact]
    public void BuiltInNameIsRefused()
    {
        File.WriteAllText(Path.Combine(_project, "clear.md"), "nope");
        var result = Load("clear");
        Assert.Empty(result.Commands);
        Assert.Contains(result.Problems, p => p.Contains("built-in"));
    }

    [Fact]
    public void UnknownFieldsAreReported_ButTheCommandLoads()
    {
        File.WriteAllText(Path.Combine(_project, "x.md"), "---\nallowed-tools: Bash\n---\ndo it");
        var result = Load();
        Assert.Single(result.Commands);
        Assert.Contains(result.Problems, p => p.Contains("allowed-tools"));
    }

    [Fact]
    public void EmptyBodyAndBadNamesAreSkipped()
    {
        File.WriteAllText(Path.Combine(_project, "empty.md"), "---\ndescription: d\n---\n   \n");
        File.WriteAllText(Path.Combine(_project, "Bad Name.md"), "hi");
        File.WriteAllText(Path.Combine(_project, "README.md"), "docs");

        var result = Load();
        Assert.Empty(result.Commands);
        Assert.Contains(result.Problems, p => p.Contains("no prompt"));
        Assert.Contains(result.Problems, p => p.Contains("valid command name"));
    }

    [Fact]
    public void MissingDirectoriesAreFine() =>
        Assert.Empty(CustomCommandLoader.Load([(Path.Combine(_root, "nope"), "user")], new HashSet<string>()).Commands);
}
