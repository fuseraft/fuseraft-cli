using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>Where the <c>web_search</c> tool searches (<c>webSearch.*</c> in settings).</summary>
public record WebSearchConfig
{
    public const string Auto    = "auto";
    public const string Off     = "off";
    public const string Brave   = "brave";
    public const string Tavily  = "tavily";
    public const string SearXng = "searxng";
    public const string Anthropic = "anthropic";

    public static readonly string[] Providers = [Auto, Brave, Tavily, SearXng, Anthropic, Off];

    /// <summary>
    /// <c>auto</c> (null) uses Brave when <c>BRAVE_API_KEY</c> is set, else Tavily when <c>TAVILY_API_KEY</c> is,
    /// else SearXNG when <see cref="Url"/> is, else Anthropic's own search when the chat's model is Anthropic's;
    /// <c>off</c> never offers the tool.
    /// </summary>
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }

    /// <summary>A SearXNG instance's base URL, e.g. <c>http://localhost:8888</c>.</summary>
    [JsonPropertyName("url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Provider is null && Url is null;
}
