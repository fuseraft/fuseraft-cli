using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>The Browser tools' Chrome and what it may reach.</summary>
public sealed record BrowserConfig
{
    /// <summary>The Chrome, Chromium or Edge to run. Null: found on PATH, in the usual install folders, or Playwright's cache.</summary>
    [JsonPropertyName("executable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Executable { get; init; }

    /// <summary>Let pages load from this machine (localhost, 127.0.0.1, ::1), to test a dev server. Other private addresses stay blocked.</summary>
    [JsonPropertyName("allowLocalhost")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AllowLocalhost { get; init; }

    /// <summary>Show the browser window instead of running headless.</summary>
    [JsonPropertyName("headed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Headed { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Executable is null && AllowLocalhost is null && Headed is null;
}
