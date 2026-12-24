using System.Text;
using Anthropic.SDK.Messaging;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Chat;

/// <summary>
/// Tools Anthropic runs on its side (web search): how their calls and results are kept in the history, and how they go
/// back. They go back as text, since a tool_result needs a tool_use of ours and Anthropic's own blocks would need the
/// encrypted content we don't keep.
/// </summary>
internal static class AnthropicServerTools
{
    /// <summary>Anthropic names its server tools' calls <c>srvtoolu_…</c>; ours never are.</summary>
    public static bool IsServerCall(string? callId) => callId?.StartsWith("srvtoolu_", StringComparison.Ordinal) == true;

    public static FunctionResultContent SearchResult(string callId, IEnumerable<ContentBase>? content, bool isError)
    {
        var hits = content?.OfType<WebSearchResultContent>().ToList() ?? [];
        var sb = new StringBuilder();
        if (isError || hits.Count == 0) sb.Append(isError ? "The search failed." : "No results.");
        for (var i = 0; i < hits.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(i + 1).Append(". ").Append(hits[i].Title).Append(" — ").Append(hits[i].Url);
            if (!string.IsNullOrEmpty(hits[i].PageAge)) sb.Append(" (").Append(hits[i].PageAge).Append(')');
        }
        return new FunctionResultContent(callId, sb.ToString());
    }

    /// <summary>The text a server call or result goes back as.</summary>
    public static string AsText(AIContent content) => content switch
    {
        FunctionCallContent call => $"[{call.Name}: {string.Join(", ", call.Arguments?.Values.Select(v => v?.ToString()) ?? [])}]",
        FunctionResultContent result => $"[results]\n{result.Result}",
        _ => string.Empty,
    };
}
