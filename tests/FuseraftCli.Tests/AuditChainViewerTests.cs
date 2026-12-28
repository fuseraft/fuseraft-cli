using System.Text.Json.Nodes;
using fuseraft.Cli.Commands.Log;
using fuseraft.Infrastructure.Agents.Acp;

namespace FuseraftCli.Tests;

public sealed class AuditChainViewerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-verify-").FullName;
    private string Chain => Path.Combine(_dir, "audit-chain.jsonl");

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Tip() => JsonNode.Parse(File.ReadLines(Chain).Last())!["hash"]!.GetValue<string>();

    // A resumed run: a fresh chain from seq 0, appended to the session's file.
    private void AppendRun(params string[] actions)
    {
        var run = Path.Combine(_dir, $"run-{Guid.NewGuid():N}.jsonl");
        foreach (var action in actions) AuditChainFile.Append(run, "system", action, "allow");
        File.AppendAllLines(Chain, File.ReadAllLines(run));
    }

    [Fact]
    public async Task AResumeThatNamesTheEntryBeforeIt_Verifies()
    {
        AppendRun("AgentRegistered", "ToolCallBlocked:x");
        AppendRun($"{AuditChainViewer.SessionResumePrefix}{Tip()}", "DriftDetected", "AgentRegistered");

        var (ok, checkedCount, failure, _) = await AuditChainViewer.VerifyFileAsync(Chain, default);

        Assert.True(ok, failure);
        Assert.Equal(5, checkedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestartWithoutTheRightClaim_IsTampering(bool wrongHash)
    {
        AppendRun("AgentRegistered", "ToolCallBlocked:x");
        AppendRun(wrongHash ? $"{AuditChainViewer.SessionResumePrefix}{new string('0', 64)}" : "AgentRegistered");

        var (ok, _, failure, _) = await AuditChainViewer.VerifyFileAsync(Chain, default);

        Assert.False(ok);
        Assert.Contains("restarts without naming", failure);
    }

    [Fact]
    public async Task AnEditAfterAResume_IsStillCaught()
    {
        AppendRun("AgentRegistered");
        AppendRun($"{AuditChainViewer.SessionResumePrefix}{Tip()}", "ToolCallBlocked:x");
        var lines = File.ReadAllLines(Chain);
        lines[^1] = lines[^1].Replace("ToolCallBlocked:x", "ToolCallBlocked:y");
        File.WriteAllLines(Chain, lines);

        var (ok, _, failure, _) = await AuditChainViewer.VerifyFileAsync(Chain, default);

        Assert.False(ok);
        Assert.Contains("modified", failure);
    }
}
