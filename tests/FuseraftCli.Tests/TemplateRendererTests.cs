using fuseraft.Cli.Templates;

namespace FuseraftCli.Tests;

public sealed class TemplateRendererTests
{
    private static readonly Dictionary<string, string?> Values = new()
    {
        ["model"]    = "gpt-4o",
        ["endpoint"] = null,
        ["project"]  = "shop",
        ["empty"]    = "",
    };

    private static string Render(string text) => TemplateRenderer.Render(text, Values, "team.yaml");

    [Theory]
    [InlineData("modelId: {{model}}", "modelId: gpt-4o")]
    [InlineData("modelId: {{ model }}", "modelId: gpt-4o")]
    [InlineData("modelId: {{MODEL}}", "modelId: gpt-4o")]
    [InlineData("team: {{project}} {{project}}", "team: shop shop")]
    public void Variables_AreReplaced(string text, string expected) =>
        Assert.Equal(expected, Render(text));

    [Fact]
    public void ALineUsingAnEmptyVariable_IsRemoved() =>
        Assert.Equal("a\nb\n", Render("a\n    endpoint: {{endpoint}}\nb\n"));

    [Fact]
    public void ALineUsingAnEmptyStringVariable_IsRemoved() =>
        Assert.Equal("a\n", Render("a\nx: {{empty}}\n"));

    [Fact]
    public void LastLineWithoutNewline_IsRemovedWhenEmpty() =>
        Assert.Equal("a\n", Render("a\nendpoint: {{endpoint}}"));

    [Fact]
    public void CrLfLineEndings_ArePreserved() =>
        Assert.Equal("a: gpt-4o\r\nb\r\n", Render("a: {{model}}\r\nx: {{endpoint}}\r\nb\r\n"));

    [Fact]
    public void BackslashBraces_AreALiteral() =>
        Assert.Equal("Use {{name}} in Jinja.", Render(@"Use \{{name}} in Jinja."));

    [Theory]
    [InlineData("{{#each items}}")]
    [InlineData("{{ .Foo }}")]
    [InlineData("{ session_id }")]
    [InlineData("{session_id} and ${HOME}")]
    public void NonVariableBraces_AreLeftAlone(string text) =>
        Assert.Equal(text, Render(text));

    [Fact]
    public void UnknownVariable_NamesFileLineAndKnownNames()
    {
        var ex = Assert.Throws<TemplateException>(() => Render("a\nmodel: {{modle}}\n"));
        Assert.Contains("team.yaml:2", ex.Message);
        Assert.Contains("{{modle}}", ex.Message);
        Assert.Contains("Known variables: empty, endpoint, model, project", ex.Message);
    }

    [Fact]
    public void UnknownVariable_OnALineThatWouldBeDropped_IsStillAnError() =>
        Assert.Throws<TemplateException>(() => Render("x: {{endpoint}} {{nope}}\n"));

    [Fact]
    public void NamesUsed_ListsEachOnceAndSkipsEscapes() =>
        Assert.Equal(["model", "testCommand"], TemplateRenderer.NamesUsed("{{model}} {{ testCommand }} {{MODEL}} \\{{ignored}}"));

    [Theory]
    [InlineData("model", true)]
    [InlineData("test_command", true)]
    [InlineData("_x", true)]
    [InlineData("2fast", false)]
    [InlineData("test-command", false)]
    [InlineData("", false)]
    public void IsValidName(string name, bool valid) =>
        Assert.Equal(valid, TemplateRenderer.IsValidName(name));
}
