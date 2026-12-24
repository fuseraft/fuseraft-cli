using System.Text.Json.Serialization;

namespace fuseraft.Core.Models.Config;

/// <summary>
/// Language servers for the <c>lsp_*</c> tools: a language (or several, comma-separated, or a file extension like
/// <c>.kiwi</c>) to the command that starts its server on stdio, e.g. <c>"python": ["pyright-langserver", "--stdio"]</c>.
/// </summary>
public sealed record LspConfig
{
    [JsonPropertyName("servers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, List<string>>? Servers { get; init; }
}
