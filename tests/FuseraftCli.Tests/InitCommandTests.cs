using System.Text.Json;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Protocol;
using fuseraft.Core;

namespace FuseraftCli.Tests;

// Generation itself writes into the working directory (.gitignore, .fuseraft/knowledge), so only the
// paths that return before writing are unit-tested here.
[Collection("FuseraftHomeEnv")] // swaps the process-wide WireProtocol.Writer and FUSERAFT_HOME
public sealed class InitCommandTests : IDisposable
{
    private readonly TextWriter _originalWriter = WireProtocol.Writer;
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), "fuseraft-init-home-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly StringWriter _out = new();

    public InitCommandTests()
    {
        WireProtocol.Writer = _out;
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
    }

    public void Dispose()
    {
        WireProtocol.Writer = _originalWriter;
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private string Error()
    {
        using var doc = JsonDocument.Parse(_out.ToString());
        return doc.RootElement.GetProperty("error").GetString()!;
    }

    private Task<int> RunAsync(InitSettings settings) =>
        new InitCommand().ExecuteAsync(null!, settings, CancellationToken.None);

    [Fact]
    public async Task ListTemplatesJson_ListsEveryBuildableTemplate()
    {
        Assert.Equal(0, await RunAsync(new InitSettings { ListTemplates = true, Json = true }));

        using var doc = JsonDocument.Parse(_out.ToString());
        var keys = doc.RootElement.GetProperty("items").EnumerateArray()
            .Select(t => t.GetProperty("key").GetString()).ToList();
        Assert.Contains("solo", keys);
        Assert.Contains("swe", keys);
        Assert.All(doc.RootElement.GetProperty("items").EnumerateArray(),
            t => Assert.False(string.IsNullOrEmpty(t.GetProperty("label").GetString())));
    }

    [Fact]
    public async Task Json_UnknownTemplate_IsErrorEnvelope()
    {
        Assert.Equal(1, await RunAsync(new InitSettings { Template = "nope", Json = true, Model = "gpt-4o" }));

        using var doc = JsonDocument.Parse(_out.ToString());
        Assert.Contains("Unknown template", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Json_ExistingFileWithoutForce_IsErrorEnvelope()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fuseraft-init-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, "keep me");
        try
        {
            Assert.Equal(1, await RunAsync(new InitSettings { Template = "solo", Json = true, Model = "gpt-4o", OutputPath = path }));

            using var doc = JsonDocument.Parse(_out.ToString());
            Assert.Contains("already exist", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal("keep me", File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ListTemplatesJson_IncludesSourceAndVariablesOfUserTemplates()
    {
        var dir = Path.Combine(_home, "templates", "mine");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "team.yaml"), TemplateLoaderTests.MinimalTeam);
        File.WriteAllText(Path.Combine(dir, "template.yaml"), "variables:\n  ticket:\n    description: Ticket ID\n");

        Assert.Equal(0, await RunAsync(new InitSettings { ListTemplates = true, Json = true }));

        using var doc = JsonDocument.Parse(_out.ToString());
        var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("built-in", items.Single(t => t.GetProperty("key").GetString() == "solo").GetProperty("source").GetString());
        var mine = items.Single(t => t.GetProperty("key").GetString() == "mine");
        Assert.Equal("user", mine.GetProperty("source").GetString());
        var variable = mine.GetProperty("variables").EnumerateArray().Single();
        Assert.Equal("ticket", variable.GetProperty("name").GetString());
        Assert.True(variable.GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task Json_RetiredTemplate_SaysWhatToUseInstead()
    {
        Assert.Equal(1, await RunAsync(new InitSettings { Template = "greenfield", Json = true, Model = "gpt-4o" }));
        Assert.Contains("use 'swe'", Error());
    }

    [Theory]
    [InlineData("novalue", "isn't name=value")]
    [InlineData("=x", "isn't name=value")]
    public async Task Json_BadVar_IsErrorEnvelope(string item, string expected)
    {
        Assert.Equal(1, await RunAsync(new InitSettings { Template = "solo", Json = true, Vars = [item] }));
        Assert.Contains(expected, Error());
    }

    [Fact]
    public async Task Json_VarTheTemplateDoesNotDeclare_IsErrorEnvelope()
    {
        Assert.Equal(1, await RunAsync(new InitSettings { Template = "solo", Json = true, Model = "gpt-4o", Vars = ["colour=red"] }));
        Assert.Contains("no variable 'colour'", Error());
    }

    [Fact]
    public async Task Json_RequiredVariableMissing_IsErrorEnvelope()
    {
        var dir = Path.Combine(_home, "templates", "needs");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "team.yaml"), TemplateLoaderTests.MinimalTeam.Replace("Do the work.", "Work on {{ticket}}."));
        File.WriteAllText(Path.Combine(dir, "template.yaml"), "variables:\n  ticket: {}\n");

        Assert.Equal(1, await RunAsync(new InitSettings { Template = "needs", Json = true, Model = "gpt-4o" }));
        Assert.Contains("--var ticket=<value>", Error());
    }

    [Fact]
    public void TryParseVars_KeepsEqualsSignsInTheValue_AndRejectsRepeats()
    {
        Assert.True(InitCommand.TryParseVars(["cmd=a=b", "x="], out var vars, out _));
        Assert.Equal("a=b", vars["cmd"]);
        Assert.Equal("", vars["x"]);

        Assert.False(InitCommand.TryParseVars(["x=1", "X=2"], out _, out var error));
        Assert.Contains("twice", error);
    }
}
