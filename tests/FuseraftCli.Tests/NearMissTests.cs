using fuseraft.Core;

namespace FuseraftCli.Tests;

public sealed class NearMissTests
{
    [Theory]
    [InlineData("hlep", "help")]
    [InlineData("sesions", "sessions")]
    [InlineData("filesWriten", "filesWritten")]
    [InlineData("HELP", "help")]
    public void Suggest_FindsTheNameMeant(string typed, string expected) =>
        Assert.Equal(expected, NearMiss.Suggest(typed, ["help", "sessions", "filesWritten", "hitl"]));

    [Fact]
    public void Suggest_NothingClose_IsNull() =>
        Assert.Null(NearMiss.Suggest("banana", ["help", "sessions"]));

    [Fact]
    public void Suggest_ShortNames_TolerateOnlyOneSlip() =>
        Assert.Null(NearMiss.Suggest("hpl", ["help"]));

    [Fact]
    public void Suggest_TwoEquallyClose_GuessesNeither() =>
        Assert.Null(NearMiss.Suggest("mode", ["model", "modes"]));

    [Fact]
    public void Distance_CountsAnAdjacentSwapAsOne() =>
        Assert.Equal(1, NearMiss.Distance("hlep", "help"));
}
