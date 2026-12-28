using fuseraft.Core.Models.Orchestration;
using fuseraft.Orchestration;

namespace FuseraftCli.Tests;

public sealed class RouteLineTests
{
    private static readonly string[] Routes = ["Tests", "Reviewer", "Coder"];

    [Theory]
    [InlineData("I fixed it.\n\nTests", "I fixed it.")]
    [InlineData("I fixed it.\n\n**Tests**\n\n", "I fixed it.")]
    [InlineData("Check passed.\n\n```\nok\n```\n\nreviewer", "Check passed.\n\n```\nok\n```")]
    [InlineData("Tests", "")]
    public void ARouteNameAloneOnTheLastLine_IsLeftOut(string content, string shown) =>
        Assert.Equal(shown, RouteLine.Hide(content, Routes));

    [Theory]
    [InlineData("The Tests pass now.")]
    [InlineData("Tests\n\nI still need to look at the discount.")]
    [InlineData("Tests pass")]
    [InlineData("I fixed it.\n\nDone")]
    public void TextThatIsntJustARouteName_IsKept(string content) =>
        Assert.Equal(content, RouteLine.Hide(content, Routes));

    [Fact]
    public void WithNoRoutes_NothingChanges() =>
        Assert.Equal("Done.\n\nTests", RouteLine.Hide("Done.\n\nTests", []));

    [Fact]
    public void Signals_AreEveryTransitionsRouteName()
    {
        var config = new OrchestrationConfig
        {
            Selection = new SelectionStrategyConfig
            {
                StateMachine = new StateMachineConfig
                {
                    States = new()
                    {
                        ["Coder"] = new StateConfig { Agent = "Coder", Transitions = [new TransitionConfig { Signal = "Tests", To = "Tests" }] },
                        ["Tests"] = new StateConfig { Agent = "Tests", Transitions = [new TransitionConfig { Signal = "Reviewer", To = "Reviewer" }, new TransitionConfig { Signal = "Coder", To = "Coder" }, new TransitionConfig { To = "end" }] },
                    },
                },
            },
        };

        Assert.Equal(["Coder", "Reviewer", "Tests"], RouteLine.Signals(config).Order());
    }
}
