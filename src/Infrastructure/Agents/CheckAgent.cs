using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using fuseraft.Core.Models.Agents;
using fuseraft.Infrastructure.Agents.Acp;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration.Tracking;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Agents;

/// <summary>
/// A check step: runs the team file's command instead of calling a model, records it like any shell command, and hands
/// off by its exit code, to the <c>when: passed</c> route on 0 and the <c>when: failed</c> route otherwise.
/// </summary>
public sealed class CheckAgent(string name, CheckRun check, ShellPlugin shell, ChangeTracker? changeTracker) : AIAgent
{
    /// <summary>The most output kept in the conversation; the end of it, where test runners put their summary.</summary>
    public const int MaxOutputChars = 6_000;

    public override string Name => name;

    protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages, AgentSession? session = null,
        AgentRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        var command = check.Config.Run;
        var args    = new Dictionary<string, object?> { ["command"] = command };
        var clock   = Stopwatch.StartNew();
        var result  = changeTracker is null
            ? await shell.RunPreApprovedAsync(command, check.Config.TimeoutSeconds, cancellationToken)
            : (await changeTracker.TrackAsync("shell_run", args,
                async ct => (object?)await shell.RunPreApprovedAsync(command, check.Config.TimeoutSeconds, ct), name, cancellationToken))?.ToString() ?? "";
        clock.Stop();

        var exitCode = AcpTerminals.ExitStatus(result)["exitCode"]!.GetValue<int>();
        var passed   = exitCode == 0 && !AcpGovernor.Failed(result);
        var callId   = "check_" + Guid.NewGuid().ToString("N")[..12];
        return new AgentResponse(
        [
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(callId, "shell_run", args)]) { AuthorName = name },
            new ChatMessage(ChatRole.Tool, [new FunctionResultContent(callId, result)]),
            new ChatMessage(ChatRole.Assistant, Report(command, passed, exitCode, clock.Elapsed, result)) { AuthorName = name },
        ]);
    }

    /// <summary>What the next agent reads: the outcome, the end of the output, and the route on its own line.</summary>
    internal string Report(string command, bool passed, int exitCode, TimeSpan took, string result)
    {
        var output = AcpTerminals.Output(result).Trim();
        if (output.Length > MaxOutputChars) output = "…" + output[^MaxOutputChars..];
        var outcome = passed ? "passed" : exitCode != 0 ? $"failed (exit {exitCode})" : "failed";
        var body = output.Length > 0 ? $"\n\n```\n{output}\n```" : "";
        return $"Check `{command}` {outcome} in {took.TotalSeconds:0.#}s.{body}\n\n{(passed ? check.PassRoute : check.FailRoute)}";
    }

    protected override async IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await RunCoreAsync(messages, session, options, cancellationToken);
        foreach (var update in response.ToAgentResponseUpdates())
            yield return update;
    }

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new CheckSession());

    protected override ValueTask<JsonElement> SerializeSessionCoreAsync(AgentSession session, JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(JsonSerializer.SerializeToElement(new { }));

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(JsonElement serializedState, JsonSerializerOptions? jsonSerializerOptions = null,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<AgentSession>(new CheckSession());

    private sealed class CheckSession : AgentSession;
}
