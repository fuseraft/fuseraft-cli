using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>A model's prices in US dollars per million tokens. Cache prices default from the input price when left out.</summary>
public sealed class ModelPrice
{
    [JsonPropertyName("input")]
    public decimal Input { get; init; }

    [JsonPropertyName("output")]
    public decimal Output { get; init; }

    /// <summary>Prompt tokens served from the provider's cache. Null: a tenth of <see cref="Input"/>.</summary>
    [JsonPropertyName("cacheRead")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? CacheRead { get; init; }

    /// <summary>Prompt tokens written to the cache. Null: <see cref="Input"/> times 1.25.</summary>
    [JsonPropertyName("cacheWrite")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? CacheWrite { get; init; }
}
