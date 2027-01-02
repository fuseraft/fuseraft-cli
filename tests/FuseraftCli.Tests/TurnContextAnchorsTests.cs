using Microsoft.Extensions.AI;
using fuseraft.Orchestration.Context;

namespace FuseraftCli.Tests;

public sealed class TurnContextAnchorsTests
{
    private static ChatMessage User(string text) => new(ChatRole.User, text);

    [Fact]
    public void AnEarlierTail_ComesBackWhereTheAgentSawIt()
    {
        var anchors = new TurnContextAnchors();
        List<ChatMessage> history = [User("task"), User("[fuseraft: A → B]")];
        var firstTail = User("[AGENT CONTEXT] turn 1");
        var first = anchors.Apply("B", [.. history, firstTail], history);

        history.AddRange([new ChatMessage(ChatRole.Assistant, "B's work"), User("[fuseraft: B → A]"), User("[fuseraft: A → B]")]);
        var secondTail = User("[AGENT CONTEXT] turn 2");
        var second = anchors.Apply("B", [.. history, secondTail], history);

        Assert.Equal(first, second.Take(first.Count));
        Assert.Same(secondTail, second[^1]);
        Assert.Equal(history.Count + 2, second.Count);
    }

    [Fact]
    public void ATailIsKeptPerAgent()
    {
        var anchors = new TurnContextAnchors();
        List<ChatMessage> history = [User("task")];
        anchors.Apply("A", [.. history, User("A's context")], history);

        var forB = anchors.Apply("B", [.. history, User("B's context")], history);

        Assert.DoesNotContain(forB, m => m.Text == "A's context");
    }

    [Fact]
    public void ATailWhoseAnchorIsGone_IsDropped()
    {
        var anchors = new TurnContextAnchors();
        List<ChatMessage> history = [User("task"), User("old turn")];
        anchors.Apply("A", [.. history, User("stale context")], history);

        List<ChatMessage> compacted = [User("[CONVERSATION SUMMARY] ...")];
        var result = anchors.Apply("A", [.. compacted, User("fresh context")], compacted);

        Assert.Equal(["[CONVERSATION SUMMARY] ...", "fresh context"], result.Select(m => m.Text));
    }

    [Fact]
    public void PastTheCap_EarlierTailsAreDroppedAllAtOnce()
    {
        var anchors = new TurnContextAnchors(maxKeptChars: 25);
        List<ChatMessage> history = [User("task")];
        for (var turn = 1; turn <= 3; turn++)
        {
            anchors.Apply("A", [.. history, User($"context {turn} xxxxxxxx")], history);
            history.Add(User($"turn {turn}"));
        }

        var result = anchors.Apply("A", [.. history, User("context 4")], history);

        // Turn 3 found turns 1 and 2 over the cap and dropped both; turn 3's own tail starts the next round.
        Assert.Equal(["context 3 xxxxxxxx", "context 4"], result.Where(m => m.Text!.StartsWith("context")).Select(m => m.Text));
    }

    [Fact]
    public void AMessageAddedToTheTail_IsKeptWithIt()
    {
        var anchors = new TurnContextAnchors();
        List<ChatMessage> history = [User("task")];
        var first = anchors.Apply("A", [.. history], history);
        var manifest = User("[Context Manifest]");
        anchors.AddToTail("A", manifest);

        history.Add(User("next"));
        var second = anchors.Apply("A", [.. history], history);

        Assert.Equal([.. first, manifest], second.Take(first.Count + 1));
    }

    [Fact]
    public void AContextWithNothingFromTheHistory_IsLeftAlone()
    {
        var anchors = new TurnContextAnchors();
        List<ChatMessage> context = [User("directive")];

        Assert.Same(context, anchors.Apply("A", context, [User("task")]));
    }

    [Fact]
    public void Clear_ForgetsEveryAgentsTails()
    {
        var anchors = new TurnContextAnchors();
        var history = new List<ChatMessage> { User("task") };
        anchors.Apply("Dev", [.. history, User("tail")], history);

        anchors.Clear();

        var context = anchors.Apply("Dev", [.. history], history);
        Assert.Single(context);
    }
}
