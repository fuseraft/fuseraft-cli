using fuseraft.Core;
using fuseraft.Infrastructure.Agents;
using fuseraft.Infrastructure.Context;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

/// <summary>Each tool call reports changes to files the agent has seen: made before it outside fuseraft, or while it ran.</summary>
public sealed class AgentMiddlewareBuilderChangeReportingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft_report_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileLedger _ledger = new() { CollectToolChanges = true };
    private readonly string _file;

    public AgentMiddlewareBuilderChangeReportingTests()
    {
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, "a.txt");
        File.WriteAllText(_file, "one\n");
        _ledger.RecordSeen(_file);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ValueTask<object?> Invoke(AIFunction tool) =>
        AgentMiddlewareBuilder.ChangeReportingInvoker(null, _ledger)(
            new FunctionInvocationContext { Function = tool, Arguments = new AIFunctionArguments(), CallContent = new FunctionCallContent("call-7", tool.Name) },
            CancellationToken.None);

    private static string Sha(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    [Fact]
    public async Task AChangeTheToolMade_IsReportedAsWhileItRan_AndNoted()
    {
        var tool = AIFunctionFactory.Create(() => { File.WriteAllText(_file, "one\ntwo\n"); return "ok"; }, "shell_run");

        var result = Assert.IsType<string>(await Invoke(tool));

        Assert.Contains("while shell_run ran", result);
        // Noted with the call it happened in and the content before and after, for the change log's order.
        var change = Assert.Single(_ledger.TakeToolChanges());
        Assert.Equal((_file, "call-7", false, Sha("one\n"), Sha("one\ntwo\n")), (change.Path, change.CallId, change.Outside, change.Before, change.After));
    }

    [Fact]
    public async Task AChangeBeforeTheTool_IsReportedAsOutside_ByNameOnly()
    {
        File.WriteAllText(_file, "one\nfrom the editor\n");
        var tool = AIFunctionFactory.Create(() => "listing", "list_files");

        var result = Assert.IsType<string>(await Invoke(tool));

        Assert.StartsWith("listing", result);
        Assert.Contains("changed outside fuseraft", result);
        Assert.DoesNotContain("from the editor", result);
        // Noted too, as found before the call: it makes an earlier pass stale, but isn't the call's own.
        var change = Assert.Single(_ledger.TakeToolChanges());
        Assert.Equal((_file, "call-7", true), (change.Path, change.CallId, change.Outside));
    }

    [Fact]
    public async Task NoChanges_LeaveTheResultAlone()
    {
        var tool = AIFunctionFactory.Create(() => "listing", "list_files");

        var result = await Invoke(tool);

        Assert.DoesNotContain("fuseraft:", result?.ToString());
    }

    [Fact]
    public async Task InASubagent_NothingIsReported_SoTheParentHearsOfIt()
    {
        var tool = AIFunctionFactory.Create(() => { File.WriteAllText(_file, "one\ntwo\n"); return "ok"; }, "shell_run");

        var result = await Task.Run(async () => { ReadScope.BeginInThisFlow(); return await Invoke(tool); });

        Assert.DoesNotContain("fuseraft:", result?.ToString());
        Assert.Single(_ledger.Sweep());
    }

    // The invoker makes each agent its own observer: one agent's read doesn't freshen another's copy, and a change the
    // other agent saw isn't reported to this one as its own.
    [Fact]
    public async Task EachAgentsCalls_SeeFilesAsThatAgent()
    {
        var ledger = new FileLedger { CollectToolChanges = true, SeparateObservers = true };
        var read = AIFunctionFactory.Create(() => { ledger.RecordSeen(_file); return "read"; }, "read_file");
        var write = AIFunctionFactory.Create(() => { File.WriteAllText(_file, "changed\n"); ledger.RecordSeen(_file); return "wrote"; }, "write_file");
        var stale = AIFunctionFactory.Create(() => ledger.IsStale(_file) ? "stale" : "fresh", "check");
        Task<object?> Call(string agent, AIFunction tool) => Task.Run(async () => await AgentMiddlewareBuilder.ChangeReportingInvoker(null, ledger, agent)(
            new FunctionInvocationContext { Function = tool, Arguments = new AIFunctionArguments(), CallContent = new FunctionCallContent("c", tool.Name) },
            CancellationToken.None));

        await Call("Developer", read);
        await Call("Reviewer", write);

        Assert.Equal("stale", ToolResultText(await Call("Developer", stale)));
        Assert.Equal("fresh", ToolResultText(await Call("Reviewer", stale)));
    }

    private static string ToolResultText(object? result) => result?.ToString()?.Split('\n')[0].Trim('"') ?? "";
}
