using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplProfileTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("coding", null)]
    [InlineData("Coding", null)]
    [InlineData("work", "work")]
    [InlineData(" WORK ", "work")]
    public void TryParse_StoresCodingAsNull(string? name, string? expected)
    {
        Assert.True(ReplProfile.TryParse(name, out var profile));
        Assert.Equal(expected, profile);
    }

    [Fact]
    public void TryParse_RejectsAnUnknownProfile() =>
        Assert.False(ReplProfile.TryParse("office", out _));

    [Fact]
    public void Work_TurnsOnDocumentsAndHttp_AndStartsGitOff()
    {
        Assert.Equal(["Documents", "Http"], ReplProfile.Plugins("work"));
        Assert.Equal(["Git"], ReplProfile.Disabled("work"));
        Assert.Empty(ReplProfile.Plugins(null));
        Assert.Empty(ReplProfile.Disabled(null));
    }
}
