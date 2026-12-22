using fuseraft.Core;
using fuseraft.Core.Models.Session;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ReplReasoningStoreTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");

    public ReplReasoningStoreTests()
    {
        Directory.CreateDirectory(_home);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        if (Directory.Exists(_home)) Directory.Delete(_home, recursive: true);
    }

    private static ChatMessage Thinking(string thought, params AIContent[] rest) =>
        new(ChatRole.Assistant, [new TextReasoningContent(thought) { ProtectedData = "sig" }, .. rest]);

    [Fact]
    public void Record_KeepsEachMessagesReasoningOnce_AcrossRepeatedSaves()
    {
        List<ChatMessage> history =
        [
            new(ChatRole.User, "go"),
            Thinking("Need a shell.", new FunctionCallContent("c1", "shell_run")),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "ok")]),
        ];
        ReplReasoningStore.Record("s1", "grok", history);
        history.Add(Thinking("Wrap up.", new TextContent("Done.")));
        ReplReasoningStore.Record("s1", "grok", history);

        var kept = ReplReasoningStore.Load("s1");

        Assert.Equal(2, kept.Count);
        Assert.Equal("Need a shell.", kept["call:c1"].Text);
        Assert.Equal("grok", kept["call:c1"].Model);
        Assert.Equal("Wrap up.", kept[ReplReasoningStore.AnchorOf(history[^1])!].Text);
        Assert.Equal(2, File.ReadAllLines(ReplReasoningStore.PathFor("s1")).Length);
    }

    [Fact]
    public void Record_NotesRedactedThinking_WithoutItsData()
    {
        var message = new ChatMessage(ChatRole.Assistant, [new TextReasoningContent(null) { ProtectedData = "opaque" }, new TextContent("Hi.")]);

        ReplReasoningStore.Record("s1", "claude", [message]);

        var entry = Assert.Single(ReplReasoningStore.Load("s1")).Value;
        Assert.True(entry.Redacted);
        Assert.Null(entry.Text);
        Assert.DoesNotContain("opaque", File.ReadAllText(ReplReasoningStore.PathFor("s1")));
    }

    [Fact]
    public void AnchorOf_SurvivesASnapshotRoundTrip()
    {
        var withCall = Thinking("a", new TextContent("Looking."), new FunctionCallContent("c1", "read_file"));
        var withText = Thinking("b", new TextContent("Part one. "), new TextContent("Part two."));

        foreach (var message in new[] { withCall, withText })
        {
            var restored = ReplSerializedMessage.From(message).Restore()!;
            Assert.Equal(ReplReasoningStore.AnchorOf(message), ReplReasoningStore.AnchorOf(restored));
            Assert.Empty(restored.Contents.OfType<TextReasoningContent>());
        }
    }

    [Fact]
    public void Record_AfterTheFileIsDeleted_WritesAgain()
    {
        var message = Thinking("x", new TextContent("y"));
        ReplReasoningStore.Record("s1", null, [message]);
        Assert.True(ReplReasoningStore.Delete("s1"));

        ReplReasoningStore.Record("s1", null, [message]);

        Assert.Single(ReplReasoningStore.Load("s1"));
    }

    [Fact]
    public void Load_SkipsALineCutShort()
    {
        Directory.CreateDirectory(ReplReasoningStore.Root);
        File.WriteAllText(ReplReasoningStore.PathFor("s1"), "{\"anchor\":\"call:a\",\"text\":\"kept\"}\n{\"anchor\":\"call:b\",\"te");

        Assert.Equal("kept", Assert.Single(ReplReasoningStore.Load("s1")).Value.Text);
    }

    [Fact]
    public void Copy_GivesAForkTheReasoning_AndBadIdsAreRefused()
    {
        ReplReasoningStore.Record("s1", null, [Thinking("x", new TextContent("y"))]);

        ReplReasoningStore.Copy("s1", "fork1");
        ReplReasoningStore.Record("../evil", null, [Thinking("x", new TextContent("z"))]);

        Assert.Single(ReplReasoningStore.Load("fork1"));
        Assert.Empty(ReplReasoningStore.Load("../evil"));
        Assert.False(File.Exists(Path.Combine(FuseraftPaths.GlobalReplSessions, "evil.jsonl")));
    }
}
