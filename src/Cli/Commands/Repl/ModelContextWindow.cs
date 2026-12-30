namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Working context-token budgets for REPL compaction and history trimming: the input limit the model's provider reports
/// when it reports one (see <see cref="Describe"/>), else the rough per-family estimates below.
///
/// <para>
/// The estimates are not an authoritative model registry — a conservative heuristic so the REPL doesn't evict
/// history at a fixed ceiling regardless of what the connected model can actually hold.
/// Deliberately budgets well under each family's advertised maximum context window, since the
/// REPL's own token estimate (<see cref="fuseraft.Core.TokenEstimator"/>) is rough and doesn't
/// account for tool-schema tokens, which aren't part of the message-history estimate but do
/// count against the same input limit.
/// </para>
/// </summary>
internal static class ModelContextWindow
{
    /// <summary>Fallback for unrecognized model IDs — local/Ollama models are typically
    /// configured with much smaller real context windows, so this is the safer assumption
    /// when the family can't be identified from the ID string.</summary>
    internal const int DefaultBudget = 80_000;

    // 128K+/1M-class frontier models.
    private const int LargeBudget = 150_000;

    // grok models: xAI serves them with windows of 256K and up, and in-turn trimming now measures against the
    // tokens xAI actually bills, so the budget can sit closer to the real window.
    private const int GrokBudget = 256_000;

    // ~128K-class models not already covered by LargeFamilyMarkers.
    private const int MediumBudget = 100_000;

    private static readonly string[] LargeFamilyMarkers =
        ["claude", "gemini", "gpt-6", "gpt-5", "gpt-4.1", "o1", "o3"];

    private static readonly string[] MediumFamilyMarkers =
        ["gpt-4o", "gpt-4", "mistral", "deepseek"];

    /// <summary>
    /// Returns the working token budget for <paramref name="modelId"/>, matched by substring
    /// so both bare model IDs (e.g. <c>claude-sonnet-5-5</c>) and provider-prefixed deployment
    /// IDs (e.g. Bedrock's <c>anthropic.claude-sonnet-4-6-20250929-v1:0</c>) resolve correctly.
    /// </summary>
    /// <param name="modelId">The model ID whose family determines the heuristic budget.</param>
    /// <param name="overrideBudget">
    /// User-configured override (<see cref="fuseraft.Core.Models.Config.ReplDefaultsConfig.ContextBudget"/>).
    /// When positive, takes precedence over the model's own limit and the per-family heuristic below.
    /// </param>
    internal static int GetBudget(string? modelId, int? overrideBudget = null) => Describe(modelId, overrideBudget).Tokens;

    /// <summary>
    /// The working budget and where it came from: <c>repl.contextBudget</c>; else the input limit the model's provider
    /// reports (see <see cref="fuseraft.Infrastructure.Storage.ModelLimitStore"/>); else a per-family estimate from its name.
    /// </summary>
    internal static (int Tokens, string Source) Describe(string? modelId, int? overrideBudget = null)
    {
        if (overrideBudget is > 0) return (overrideBudget.Value, "repl.contextBudget");
        if (fuseraft.Infrastructure.Storage.ModelLimitStore.Known(modelId) is { } limit) return (limit.Tokens, limit.Source);
        return (Estimate(modelId), "estimated from the model name");
    }

    private static int Estimate(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return DefaultBudget;

        if (modelId.Contains("grok", StringComparison.OrdinalIgnoreCase))
            return GrokBudget;
        if (LargeFamilyMarkers.Any(m => modelId.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return LargeBudget;
        if (MediumFamilyMarkers.Any(m => modelId.Contains(m, StringComparison.OrdinalIgnoreCase)))
            return MediumBudget;

        return DefaultBudget;
    }

    /// <summary>
    /// The per-turn <c>read_file</c> budget, in chars, for a working context budget of
    /// <paramref name="contextTokenBudget"/> tokens: half of it. The other half is left for the
    /// system prompt, tool schemas, conversation history, and everything else the turn produces.
    /// So a 150K-token model can read ~300K chars in a turn (a 256K grok model ~512K) and an unrecognized one ~160K, instead
    /// of every model getting the same 150K — and raising <c>repl.contextBudget</c> for a model
    /// with a larger real window raises this with it.
    /// </summary>
    internal static int GetReadBudgetChars(int contextTokenBudget) =>
        fuseraft.Core.TokenEstimator.EstimateChars(contextTokenBudget / 2);
}
