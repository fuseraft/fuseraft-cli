using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ModelContextWindowTests
{
    [Theory]
    [InlineData("gpt-6.3-astra", 150_000)]
    [InlineData("gpt-6-luna", 150_000)]
    [InlineData("azure/gpt-6.2-sol", 150_000)]
    [InlineData("gemini-helium", 150_000)]
    [InlineData("grok-4.7", 256_000)]
    [InlineData("deepseek-flash", 100_000)]
    [InlineData("llama3.2", 80_000)]
    public void Estimate_FollowsTheModelFamily(string model, int expected) =>
        Assert.Equal(expected, ModelContextWindow.GetBudget(model));
}
