using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>How fuseraft manages the model's context, shared by the REPL and <c>fuseraft run</c>.</summary>
public record ContextConfig
{
    public const string Adaptive = "adaptive";
    public const string Fixed    = "fixed";

    /// <summary>
    /// <c>adaptive</c> scales the offload threshold to the model's window, trims by use, trims when the provider's cache
    /// has gone cold, and tunes itself from what the session shows; <c>fixed</c> keeps the old constant limits. Null is adaptive.
    /// </summary>
    [JsonPropertyName("policy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Policy { get; init; }

    /// <summary>True when the policy is <c>fixed</c>.</summary>
    [JsonIgnore]
    public bool IsFixed => string.Equals(Policy, Fixed, StringComparison.OrdinalIgnoreCase);
}
