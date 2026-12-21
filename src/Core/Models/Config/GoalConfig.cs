using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>Defaults for the REPL's <c>/goal</c> loop: how many audits, how many tokens, and which model audits it.</summary>
public record GoalConfig
{
    /// <summary>Audits a goal gets when <c>--max</c> isn't given. Null uses the built-in default of 5.</summary>
    [JsonPropertyName("maxIterations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxIterations { get; init; }

    /// <summary>Input and output tokens a goal's turns may use before it stops. Null sets no limit.</summary>
    [JsonPropertyName("maxTokenBudget")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxTokenBudget { get; init; }

    /// <summary>Model that audits whether the goal is met, e.g. a cheaper one. Null audits with the chat's model.</summary>
    [JsonPropertyName("judgeModel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JudgeModel { get; init; }

    [JsonIgnore]
    public bool IsEmpty => MaxIterations is null && MaxTokenBudget is null && string.IsNullOrWhiteSpace(JudgeModel);
}
