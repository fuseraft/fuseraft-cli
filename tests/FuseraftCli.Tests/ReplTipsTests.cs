using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

public sealed class ReplTipsTests
{
    private static readonly HashSet<string> None = [];
    private static ReplTips.TurnFacts Quiet => new(false, 0, true, null, 1);

    [Fact]
    public void AQuietTurn_EarnsNoTip() =>
        Assert.Null(ReplTips.AfterTurn(Quiet, None));

    [Fact]
    public void FirstTurnThatChangesFiles_PointsAtDiffAndUndo() =>
        Assert.Contains("/undo", ReplTips.AfterTurn(Quiet with { ChangedFiles = true }, None)!.Text);

    [Fact]
    public void ATipSeenOnce_IsNotShownAgain_TheNextOneIs()
    {
        var turn = Quiet with { ChangedFiles = true, ToolCalls = ReplTips.ToolCallsBeforeGoalTip };
        Assert.Equal("goal", ReplTips.AfterTurn(turn, new HashSet<string> { "after-edit" })!.Id);
    }

    [Fact]
    public void ManyApprovals_UnderPlainHitl_PointAtSmart() =>
        Assert.Contains("/hitl smart", ReplTips.AfterTurn(Quiet with { OneOffApprovals = ReplTips.ApprovalsBeforeTip }, None)!.Text);

    [Fact]
    public void ManyApprovals_WithSmartAlreadyOn_EarnNoTip() =>
        Assert.Null(ReplTips.AfterTurn(Quiet with { OneOffApprovals = 20, PlainHitl = false }, None));

    [Fact]
    public void TheModelLoadingASkill_PointsAtRunningItDirectly() =>
        Assert.Contains("$commit runs that skill", ReplTips.AfterTurn(Quiet with { SkillTheModelLoaded = "commit" }, None)!.Text);

    [Fact]
    public void SkillLoaded_ReadsTheSkillFromTheLoadSkillCall()
    {
        var turn = new[]
        {
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("1", "read_file", new Dictionary<string, object?> { ["path"] = "a.py" })]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("2", "load_skill", new Dictionary<string, object?> { ["skillName"] = "commit" })]),
        };
        Assert.Equal("commit", ReplTips.SkillLoaded(turn));
    }

    [Fact]
    public void SkillLoaded_NoLoadSkillCall_IsNull() =>
        Assert.Null(ReplTips.SkillLoaded([new ChatMessage(ChatRole.Assistant, "done")]));

    [Fact]
    public void AtStart_SeveralChatsHere_PointsAtResume() =>
        Assert.Contains("--resume", ReplTips.AtStart(ReplTips.ChatsBeforeResumeTip, resumed: false, None)!.Text);

    [Fact]
    public void AtStart_AlreadyResuming_EarnsNoTip() =>
        Assert.Null(ReplTips.AtStart(10, resumed: true, None));

    [Fact]
    public void MarkSeen_IsRememberedAcrossReads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tips-{Guid.NewGuid():N}", "tips.json");
        try
        {
            ReplTips.MarkSeen("after-edit", path);
            ReplTips.MarkSeen("goal", path);
            Assert.Equal(["after-edit", "goal"], ReplTips.Seen(path).Order());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    [Fact]
    public void Seen_NoFileYet_IsEmpty() =>
        Assert.Empty(ReplTips.Seen(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json")));
}
