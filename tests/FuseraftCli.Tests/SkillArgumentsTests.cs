using fuseraft.Core.Skills;

namespace FuseraftCli.Tests;

public sealed class SkillArgumentsTests
{
    [Fact]
    public void Arguments_FillsWithEverythingTyped() =>
        Assert.Equal("Fix issue 42 in api", SkillArguments.Fill("Fix issue $ARGUMENTS", "42 in api", positional: false));

    [Fact]
    public void Positional_TakesOneWordEach_QuotesGroup() =>
        Assert.Equal("Compare old api with new", SkillArguments.Fill("Compare $1 with $2", "\"old api\" new", positional: true));

    [Fact]
    public void Positional_MissingWord_IsEmpty() =>
        Assert.Equal("Branch: ", SkillArguments.Fill("Branch: $2", "only-one", positional: true));

    [Fact]
    public void Positional_InCode_IsFilledToo() =>
        Assert.Equal("Run `gh issue view 42` for 42", SkillArguments.Fill("Run `gh issue view $1` for $1", "42", positional: true));

    [Fact]
    public void Arguments_InCode_IsStillFilled() =>
        Assert.Equal("```\ngit commit -m \"tax fix\"\n```", SkillArguments.Fill("```\ngit commit -m \"$ARGUMENTS\"\n```", "tax fix", positional: true));

    [Fact]
    public void WithoutAHint_ShellDollarsUseNoPlaceholders() =>
        Assert.False(SkillArguments.UsesPlaceholders("Run:\n```\nawk '{print $1}'\n```", positional: false));

    [Fact]
    public void WithoutAHint_DollarDigitsAreProse() =>
        Assert.Equal("Costs $5 for bar", SkillArguments.Fill("Costs $5 for $ARGUMENTS", "bar", positional: false));

    [Fact]
    public void Clear_EmptiesPlaceholders() =>
        Assert.Equal("Fix issue  now", SkillArguments.Clear("Fix issue $ARGUMENTS now", positional: false));

    [Fact]
    public void Clear_ASkillFile_ReadsItsHint()
    {
        Assert.Equal("---\nname: x\nargument-hint: <n>\n---\nIssue  in ``",
            SkillArguments.Clear("---\nname: x\nargument-hint: <n>\n---\nIssue $1 in `$1`"));
        Assert.Equal("---\nname: x\n---\nCosts $5", SkillArguments.Clear("---\nname: x\n---\nCosts $5"));
        Assert.Equal("---\nname: x\nmetadata:\n  argument-hint: <n>\n---\nIssue ",
            SkillArguments.Clear("---\nname: x\nmetadata:\n  argument-hint: <n>\n---\nIssue $1"));
    }

    [Fact]
    public void Hint_ReadsTheTopLevelField_ThenMetadata()
    {
        Assert.Equal("<file>", SkillArguments.Hint("---\nname: x\nargument-hint: <file>\n---\nbody", null));
        Assert.Equal("<pr>", SkillArguments.Hint("---\nname: x\n---\nbody", new Dictionary<string, string> { ["argument-hint"] = "<pr>" }));
        Assert.Null(SkillArguments.Hint("---\nname: x\n---\nbody", null));
    }

    // An unquoted [ starts a YAML list, so a hint with optional flags is written in quotes.
    [Fact]
    public void Hint_InQuotes_IsReadWithoutThem() =>
        Assert.Equal("[--strict] [--base <branch>] <file>",
            SkillArguments.Hint("---\nname: x\nargument-hint: \"[--strict] [--base <branch>] <file>\"\n---\nbody", null));
}
