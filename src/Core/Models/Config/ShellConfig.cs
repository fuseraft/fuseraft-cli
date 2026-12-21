using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>Which of this machine's environment variables the REPL's shell commands inherit.</summary>
public record ShellConfig
{
    public const string InheritAll  = "all";
    public const string InheritCore = "core";

    /// <summary><c>all</c> (null) passes every variable; <c>core</c> only what's needed to run programs (PATH, HOME, locale, temp folders).</summary>
    [JsonPropertyName("inheritEnv")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InheritEnv { get; init; }

    /// <summary>Variables commands never see, as case-insensitive globs such as <c>AWS_*</c> or <c>*_TOKEN</c>.</summary>
    [JsonPropertyName("excludeEnv")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ExcludeEnv { get; init; }

    /// <summary>Leave out every variable named like a secret (KEY, TOKEN, SECRET, PASSWORD, …).</summary>
    [JsonPropertyName("excludeSecretEnv")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExcludeSecretEnv { get; init; }

    [JsonIgnore]
    public bool IsEmpty => InheritEnv is null && ExcludeEnv is not { Count: > 0 } && ExcludeSecretEnv is null;
}
