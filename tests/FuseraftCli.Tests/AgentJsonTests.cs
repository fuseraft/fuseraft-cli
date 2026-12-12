using System.Text.Json;
using fuseraft.Orchestration.Contracts;

namespace FuseraftCli.Tests;

public sealed class AgentJsonTests
{
    [Fact]
    public void Repair_RawControlCharactersInsideStrings_AreEscaped()
    {
        var repaired = AgentJson.Repair("{\"command\":\"line one\nline\ttwo\u0001\"}");

        var command = JsonDocument.Parse(repaired).RootElement.GetProperty("command").GetString();
        Assert.Equal("line one\nline\ttwo\u0001", command);
    }

    [Fact]
    public void Repair_ValidJson_IsReturnedUnchanged()
    {
        const string json = "{\n  \"a\": \"quote \\\" and \\\\ backslash\\n\",\n  \"b\": [1, 2]\n}";

        Assert.Same(json, AgentJson.Repair(json));
    }

    [Fact]
    public void Repair_EscapedQuoteBeforeANewline_StaysInsideTheString()
    {
        var repaired = AgentJson.Repair("{\"c\":\"say \\\"hi\\\"\nbye\"}");

        Assert.Equal("say \"hi\"\nbye", JsonDocument.Parse(repaired).RootElement.GetProperty("c").GetString());
    }
}
