using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Agents;

namespace FuseraftCli.Tests;

/// <summary>A team agent that loads a skill typed no arguments, so the skill's placeholders reach it empty.</summary>
public sealed class AgentMiddlewareBuilderSkillPlaceholderTests
{
    private static async Task<object?> Invoke(string toolName, string result)
    {
        var tool = AIFunctionFactory.Create(() => result, toolName);
        var invoker = AgentMiddlewareBuilder.ClearSkillPlaceholders(
            (context, ct) => context.Function.InvokeAsync(context.Arguments, ct));
        return await invoker(new FunctionInvocationContext { Function = tool, Arguments = new AIFunctionArguments() }, CancellationToken.None);
    }

    [Fact]
    public async Task LoadSkill_EmptiesItsPlaceholders() =>
        Assert.Equal("Review PR  now.", (await Invoke("load_skill", "Review PR $ARGUMENTS now."))?.ToString());

    [Fact]
    public async Task OtherTools_AreLeftAlone() =>
        Assert.Contains("$ARGUMENTS", (await Invoke("read_file", "echo $ARGUMENTS"))?.ToString());
}
