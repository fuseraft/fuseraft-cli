using fuseraft.Core.Skills;

namespace FuseraftCli.Tests;

/// <summary>
/// <see cref="SkillArguments"/> fills placeholders as Claude Code 2.1 does; each case below matches what it sent a model
/// for the same skill and words.
/// </summary>
public sealed class SkillArgumentsTests
{
    private static readonly SkillArguments.Spec Named = new(null, ["issue", "branch", "extra"]);

    private static string Expand(string body, string args, SkillArguments.Spec? spec = null) =>
        SkillArguments.Expand(body, args, spec ?? SkillArguments.Spec.None);

    [Fact]
    public void Indexes_CountFromZero_QuotesGroup() =>
        Assert.Equal("zero=[42] one=[feature x] idx=[feature x]",
            Expand("zero=[$0] one=[$1] idx=[$ARGUMENTS[1]]", "42 \"feature x\""));

    [Fact]
    public void Arguments_IsEverythingAsTyped() =>
        Assert.Equal("all=[42 \"feature x\"]", Expand("all=[$ARGUMENTS]", "42 \"feature x\""));

    [Fact]
    public void AnIndexWithNoWord_StaysAsWritten() =>
        Assert.Equal("two=[$2] price=[$5] for 42", Expand("two=[$2] price=[$5] for $0", "42"));

    [Fact]
    public void Names_MapToPlaces_AMissingOneIsEmpty() =>
        Assert.Equal("issue=[42] extra=[]", Expand("issue=[$issue] extra=[$extra]", "42 dev", Named));

    [Fact]
    public void AnEscapedDollar_IsLeftAsWritten() =>
        Assert.Equal("esc=[\\$1] one=[b]", Expand("esc=[\\$1] one=[$1]", "a b"));

    [Fact]
    public void Code_IsFilledToo() =>
        Assert.Equal("`echo b`", Expand("`echo $1`", "a b"));

    [Fact]
    public void AWordThatLooksLikeAPlaceholder_IsNotFilledAgain() =>
        Assert.Equal("Summarize $ARGUMENTS from yesterday", Expand("Summarize $ARGUMENTS", "$ARGUMENTS from yesterday"));

    [Fact]
    public void NothingTookTheWords_TheyFollowAsArguments() =>
        Assert.Equal("Do it.\n\nARGUMENTS: hello there", Expand("Do it.\n", "hello there"));

    [Fact]
    public void AnIndexThatGotNoWord_DoesNotCountAsTakingThem() =>
        Assert.Equal("first=[$1]\n\nARGUMENTS: alpha", Expand("first=[$1]", "alpha"));

    [Fact]
    public void AnIndexThatGotAWord_TakesThem() =>
        Assert.Equal("first=[beta]", Expand("first=[$1]", "alpha beta"));

    [Fact]
    public void ANamedPlaceholder_TakesThemEvenWhenEmpty() =>
        Assert.Equal("extra=[]", Expand("extra=[$extra]", "42", Named));

    [Fact]
    public void NoWords_EmptiesArgumentsAndNames_KeepsIndexes() =>
        Assert.Equal("zero=[$0] all=[] issue=[]", Expand("zero=[$0] all=[$ARGUMENTS] issue=[$issue]", "", Named));

    [Fact]
    public void TheFrontmatter_IsNotFilled() =>
        Assert.Equal("---\nname: x\ndescription: costs $0\n---\nUse a.",
            Expand("---\nname: x\ndescription: costs $0\n---\nUse $0.", "a"));

    [Fact]
    public void Clear_ReadsNamesFromTheSkillFile() =>
        Assert.Equal("---\nname: x\narguments: [issue, branch]\n---\nFix  on $0",
            SkillArguments.Clear("---\nname: x\narguments: [issue, branch]\n---\nFix $issue on $0"));

    [Theory]
    [InlineData("arguments: issue branch\n")]
    [InlineData("arguments: [issue, branch]\n")]
    [InlineData("arguments:\n  - issue\n  - branch\n")]
    [InlineData("metadata:\n  arguments: issue branch\n")]
    public void Names_ReadEveryWayTheyreWritten(string frontmatter) =>
        Assert.Equal(["issue", "branch"], SkillArguments.Read($"---\nname: x\n{frontmatter}---\nbody", null).Names);

    [Fact]
    public void Hint_ReadsTheTopLevelField_ThenMetadata()
    {
        Assert.Equal("<file>", SkillArguments.Read("---\nname: x\nargument-hint: <file>\n---\nbody", null).Hint);
        Assert.Equal("<pr>", SkillArguments.Read("---\nname: x\nmetadata:\n  argument-hint: <pr>\n---\nbody", null).Hint);
        Assert.Equal("<pr>", SkillArguments.Read("---\nname: x\n---\nbody", new Dictionary<string, string> { ["argument-hint"] = "<pr>" }).Hint);
        Assert.Same(SkillArguments.Spec.None, SkillArguments.Read("---\nname: x\n---\nbody", null));
    }

    // An unquoted [ starts a YAML list, so a hint with optional flags is written in quotes.
    [Fact]
    public void Hint_InQuotes_IsReadWithoutThem() =>
        Assert.Equal("[--strict] [--base <branch>] <file>",
            SkillArguments.Read("---\nname: x\nargument-hint: \"[--strict] [--base <branch>] <file>\"\n---\nbody", null).Hint);
}
