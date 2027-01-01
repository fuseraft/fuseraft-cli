using fuseraft.Orchestration.Tracking;

namespace FuseraftCli.Tests;

public sealed class OutputExcerptTests
{
    [Fact]
    public void ShortOutput_IsKeptWhole()
    {
        var output = new string('x', 2 * OutputExcerpt.Half);

        Assert.Same(output, OutputExcerpt.Of(output));
    }

    // A verdict printed last ("BUILD SUCCEEDED") survives, and the cut can't join the two ends into text neither had.
    [Fact]
    public void LongOutput_KeepsItsStartAndItsEnd()
    {
        var output = "START\n" + new string('a', 3000) + "BUI" + new string('b', 3000) + "LD SUCCEEDED";

        var excerpt = OutputExcerpt.Of(output);

        Assert.StartsWith("START\n", excerpt);
        Assert.EndsWith("LD SUCCEEDED", excerpt);
        Assert.Contains($"[… {output.Length - 2 * OutputExcerpt.Half} characters not kept …]", excerpt);
        Assert.DoesNotContain("BUILD SUCCEEDED", excerpt);
        Assert.True(excerpt.Length < 2 * OutputExcerpt.Half + 60);
    }
}
