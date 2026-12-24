using fuseraft.Cli.Completion;

namespace FuseraftCli.Tests;

public sealed class ShellCompletionTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="utf-8"?>
        <Model>
          <Command Name="__default_command" IsBranch="false" IsDefault="true">
            <Parameters>
              <Option Short="m" Long="model" Value="ID" Kind="scalar" />
              <Option Short="" Long="yolo" Value="NULL" Kind="flag" />
            </Parameters>
          </Command>
          <Command Name="exec" IsBranch="false">
            <Parameters>
              <Argument Name="TASK" Position="0" />
              <Option Short="o" Long="output" Value="FORMAT" Kind="scalar" />
              <Option Short="" Long="approve" Value="MODE" Kind="scalar" />
              <Option Short="" Long="stdin" Value="NULL" Kind="flag" />
            </Parameters>
          </Command>
          <Command Name="skills" IsBranch="true">
            <Command Name="list" IsBranch="false" />
            <Command Name="add" IsBranch="false" />
          </Command>
        </Model>
        """;

    private static List<string> Complete(int index, params string[] words) =>
        ShellCompletion.Complete(ShellCompletion.Parse(Xml), words, index).ToList();

    [Fact]
    public void TopLevel_ListsCommandsByPrefix()
    {
        Assert.Equal(["exec", "skills"], Complete(1, "fuseraft", ""));
        Assert.Equal(["skills"], Complete(1, "fuseraft", "sk"));
    }

    [Fact]
    public void Branch_ListsItsSubcommands()
    {
        Assert.Equal(["add", "list"], Complete(2, "fuseraft", "skills", ""));
    }

    [Fact]
    public void Dash_ListsTheCommandsOptions()
    {
        Assert.Equal(["--approve"], Complete(2, "fuseraft", "exec", "--ap"));
        Assert.Contains("--help", Complete(2, "fuseraft", "exec", "-"));
        Assert.Contains("--yolo", Complete(1, "fuseraft", "--"));
    }

    [Fact]
    public void AnOptionsValue_FallsBackToTheShell_AndIsSkippedAfterwards()
    {
        Assert.Empty(Complete(3, "fuseraft", "exec", "-o", ""));
        Assert.Empty(Complete(2, "fuseraft", "-m", ""));
        // -m's value isn't taken for a command name.
        Assert.Equal(["add", "list"], Complete(4, "fuseraft", "-m", "skills", "skills", ""));
        Assert.Equal(["--approve"], Complete(4, "fuseraft", "exec", "--stdin", "x", "--ap"));
    }

    [Fact]
    public void Answer_ReadsIndexAndWords()
    {
        var output = new StringWriter();
        Assert.True(ShellCompletion.Answer([ShellCompletion.Verb, "1", "fuseraft", "ex"], Xml, output));
        Assert.Equal("exec", output.ToString().Trim());
        Assert.False(ShellCompletion.Answer([ShellCompletion.Verb, "1"], "not xml", output));
    }

    [Fact]
    public void EveryShellHasAScript_ThatCallsBack()
    {
        foreach (var shell in ShellCompletion.Shells)
            Assert.Contains("__complete", ShellCompletion.Script(shell));
        Assert.Null(ShellCompletion.Script("tcsh"));
    }
}
