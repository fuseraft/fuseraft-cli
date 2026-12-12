using fuseraft.Core.Models;
using fuseraft.Orchestration.Context;
using Xunit;

namespace fuseraft.Tests;

public sealed class ToolTraceTests
{
    [Fact]
    public void BuildBlock_ListsEachCallWithItsOutcome()
    {
        var messages = new List<AgentMessage>
        {
            new()
            {
                AgentName = "Dev", TurnIndex = 2, Content = "done",
                ToolCalls = [new ToolCallRecord("write_file", "src/a.cs", true),
                             new ToolCallRecord("shell_run", null, false)],
            },
        };

        var block = ToolTrace.BuildBlock(messages);

        Assert.NotNull(block);
        Assert.StartsWith("[TOOL CALL TRACE", block);
        Assert.Contains("Turn 3 [Dev]: ✓ write_file(src/a.cs)", block);
        Assert.Contains("Turn 3 [Dev]: ✗ shell_run", block);
    }

    [Fact]
    public void BuildBlock_NoCalls_IsNull()
    {
        Assert.Null(ToolTrace.BuildBlock([new AgentMessage { AgentName = "Dev", Content = "hi" }]));
        Assert.Null(ToolTrace.BuildBlock([]));
    }
}
