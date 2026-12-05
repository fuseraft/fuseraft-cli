using Microsoft.Extensions.AI;
using fuseraft.Core;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// Transparent proxy that offloads oversized tool results to the
/// <see cref="ToolResultArtifactStore"/> so large outputs never enter the conversation
/// history verbatim. The inline result is replaced with a compact reference stub that
/// tells the agent how to access specific sections via targeted follow-up reads.
/// </summary>
internal sealed class ToolResultOffloadFilter(AIFunction inner, ToolResultArtifactStore store, Func<int>? thresholdChars = null)
    : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        // A tool that caps its own output can save the whole of it here (see ToolOutputSpill).
        ToolOutputSpill.Current = store;
        var result = await InnerFunction.InvokeAsync(arguments, cancellationToken);

        // AIFunctionFactory-built functions (every real plugin tool) hand back a JsonElement
        // here, not the raw string InnerFunction's method returned — a bare `result is string`
        // check misses that entirely, which silently disabled offloading for every tool call.
        // See ToolResultText's doc comment for the two other places this exact trap was found.
        if (ToolResultText.AsStringOrNull(result) is { } s)
        {
            // An MCP server's JSON answer is often one long line; laid out, the stored copy can be read and
            // searched a row at a time.
            if (result is AIContent or IEnumerable<AIContent>)
                s = fuseraft.Infrastructure.Mcp.McpToolResult.Display(result, indentJson: true);
            var hint = ToolCallHelper.SummarizeArgs(arguments) ?? string.Empty;
            if (store.TryOffload(Name, hint, s, thresholdChars?.Invoke() ?? store.EffectiveThresholdChars, out var stub))
                return stub;
        }

        return result;
    }
}
