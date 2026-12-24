using System.Text.Json;
using fuseraft.Cli;
using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public class ExecCommandTests
{
    [Theory]
    [InlineData(null, null, null)]
    [InlineData("  ", "\n", null)]
    [InlineData("fix it", null, "fix it")]
    [InlineData(null, " from stdin \n", "from stdin")]
    public void ComposeTask_ArgumentOrStdin(string? arg, string? piped, string? expected) =>
        Assert.Equal(expected, ExecCommand.ComposeTask(arg, piped));

    [Fact]
    public void ComposeTask_Both_PutsStdinAfterTheTask()
    {
        var task = ExecCommand.ComposeTask("review this", "diff --git a b");
        Assert.StartsWith("review this", task);
        Assert.Contains("<stdin>\ndiff --git a b\n</stdin>", task);
    }

    [Fact]
    public async Task Summary_CarriesReplyFilesDenialsAndUsage()
    {
        var run = new ExecRun("t") { Sent = true, LastReply = "done", SessionId = "abc", Usage = (10, 2, 4) };
        run.AddFiles([('M', "a.cs"), ('A', "b.cs")]);
        run.AddFiles([('D', "a.cs")]);
        var approvals = new ExecApprovalService(ExecApproveMode.Edits);
        await approvals.PromptShellCommandAsync("rm -rf x");

        var json = JsonSerializer.Serialize(ExecCommand.Summary(run, approvals, ok: true));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("abc", root.GetProperty("sessionId").GetString());
        Assert.Equal("done", root.GetProperty("reply").GetString());
        Assert.Equal("edits", root.GetProperty("approve").GetString());
        Assert.Equal(2, root.GetProperty("files").GetArrayLength());
        Assert.Equal("D", root.GetProperty("files")[1].GetProperty("change").GetString());
        Assert.Contains("rm -rf x", root.GetProperty("denied")[0].GetString());
        Assert.Equal(10, root.GetProperty("usage").GetProperty("inputTokens").GetInt64());
    }
}
