using Microsoft.Extensions.AI;
using fuseraft.Orchestration.Validation;

namespace FuseraftCli.Tests;

public sealed class RequireSessionContextWriteValidatorTests
{
    private readonly RequireSessionContextWriteValidator _validator = new();

    private static ChatMessage Boundary() => new(ChatRole.User, "[fuseraft: Planner → Developer]");

    private static (ChatMessage call, ChatMessage result) Tool(string name, string id) =>
        (new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name)]) { AuthorName = "Developer" },
         new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, "ok")]));

    [Fact]
    public async Task WriteThisVisit_Passes()
    {
        var (c, r) = Tool("session_context_write", "w1");

        var result = await _validator.ValidateAsync([Boundary(), c, r]);

        Assert.True(result.IsValid);
    }

    // A correction for another gate re-invokes the agent; the context it already wrote is still written.
    [Fact]
    public async Task WriteBeforeACorrection_Passes()
    {
        var (c, r) = Tool("session_context_write", "w1");
        var (c2, r2) = Tool("read_file", "r1");

        var result = await _validator.ValidateAsync(
            [Boundary(), c, r, new ChatMessage(ChatRole.User, "Handoff blocked: write the test report."), c2, r2]);

        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task WriteBeforeTheAgentTookOver_Fails()
    {
        var (c, r) = Tool("session_context_write", "w1");
        var (c2, r2) = Tool("read_file", "r1");

        var result = await _validator.ValidateAsync([c, r, Boundary(), c2, r2]);

        Assert.False(result.IsValid);
        Assert.Contains("session_context_write", result.ErrorMessage);
    }
}
