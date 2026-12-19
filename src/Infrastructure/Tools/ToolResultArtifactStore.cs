using System.Text.Json;
using System.Text.Json.Serialization;

namespace fuseraft.Infrastructure.Tools;

/// <summary>
/// Offloads large tool results to disk so they never enter the conversation history verbatim.
/// Each oversized result is written under the session artifacts directory, as a JSON record
/// and as the plain text itself, and the tool's inline result is replaced with a compact stub
/// naming the text file, so the agent can read sections of it or search it with the file tools
/// (which have to be allowed to read the directory — see the REPL's FileSystemPlugin).
/// </summary>
public sealed class ToolResultArtifactStore
{
    private string?                 _artifactsDir;
    private readonly EventEmitter?  _emitter;

    /// <summary>Results larger than this are offloaded, unless <see cref="ThresholdProvider"/> says otherwise. Default: 40,000 chars (~10k tokens).</summary>
    public int ThresholdChars { get; init; } = 40_000;

    /// <summary>When set, the threshold to use instead of <see cref="ThresholdChars"/>: the session's, which follows its model's window.</summary>
    public Func<int>? ThresholdProvider { get; set; }

    /// <summary>The threshold in force now.</summary>
    public int EffectiveThresholdChars => ThresholdProvider?.Invoke() ?? ThresholdChars;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented              = true,
        DefaultIgnoreCondition     = JsonIgnoreCondition.WhenWritingNull,
    };

    public ToolResultArtifactStore(string? artifactsDir, EventEmitter? eventEmitter = null)
    {
        _artifactsDir = artifactsDir;
        _emitter      = eventEmitter;
    }

    /// <summary>
    /// Re-scopes this store to a different session's artifacts directory. Needed because
    /// <c>fuseraft serve</c> builds one orchestrator — and therefore one
    /// <see cref="ToolResultArtifactStore"/> instance — for the whole daemon's lifetime and
    /// reuses it across every dispatched task; without this, offloading stays permanently bound
    /// to (or disabled by) whichever session ID the daemon happened to start with.
    /// </summary>
    public void Rebind(string? artifactsDir) => _artifactsDir = artifactsDir;

    /// <summary>
    /// If <paramref name="content"/> exceeds <see cref="ThresholdChars"/>, writes it to disk
    /// and returns <c>true</c> with a compact reference <paramref name="stub"/>. Otherwise
    /// returns <c>false</c> and <paramref name="stub"/> is set to <paramref name="content"/>.
    /// </summary>
    public bool TryOffload(string toolName, string hint, string content, out string stub) =>
        TryOffload(toolName, hint, content, EffectiveThresholdChars, out stub);

    /// <summary>As <see cref="TryOffload(string, string, string, out string)"/>, against <paramref name="thresholdChars"/>.</summary>
    public bool TryOffload(string toolName, string hint, string content, int thresholdChars, out string stub)
    {
        if (content.Length <= thresholdChars || Save(toolName, hint, content) is not { } saved)
        {
            stub = content;
            return false;
        }

        stub = BuildStub(toolName, hint, content, saved.Id, saved.TextPath);
        return true;
    }

    /// <summary>Stores <paramref name="content"/> whatever its size; returns its ID and the path of its plain-text copy, or null when it can't.</summary>
    public (string Id, string TextPath)? Save(string source, string hint, string content)
    {
        if (_artifactsDir is null) return null;

        var id = Guid.NewGuid().ToString("N")[..12];
        try
        {
            Directory.CreateDirectory(_artifactsDir);
            File.WriteAllText(
                Path.Combine(_artifactsDir, $"{id}.json"),
                JsonSerializer.Serialize(new ToolResultArtifact
                {
                    Id      = id,
                    Tool    = source,
                    Hint    = hint,
                    Chars   = content.Length,
                    Content = content,
                }, JsonOpts));
            // The JSON record holds the content as one escaped string, which line-based reads and searches
            // can't use; this copy is what the stub points the agent at.
            File.WriteAllText(TextPath(id), content);
        }
        catch
        {
            return null;
        }

        if (_emitter is not null)
            _ = _emitter.EmitAsync(EventTypes.ArtifactCreated, payload: new
            {
                id,
                tool  = source,
                chars = content.Length,
            });

        return (id, TextPath(id));
    }

    private string TextPath(string id) => Path.GetFullPath(Path.Combine(_artifactsDir!, $"{id}.txt"));

    /// <summary>Loads artifact content by ID. Returns null if not found.</summary>
    public string? TryResolve(string id)
    {
        if (_artifactsDir is null) return null;
        var path = Path.Combine(_artifactsDir, $"{id}.json");
        if (!File.Exists(path)) return null;
        try
        {
            var artifact = JsonSerializer.Deserialize<ToolResultArtifact>(
                File.ReadAllText(path), JsonOpts);
            return artifact?.Content;
        }
        catch { return null; }
    }

    private static string BuildStub(string toolName, string hint, string content, string id, string textPath) =>
        $"[result offloaded — {content.Length:N0} chars stored to artifact store]\n" +
        $"Tool: {toolName} | {hint}\n" +
        $"Artifact: {id}\n" +
        $"Full result: {textPath}\n" +
        ToolResultOutline.Build(content) +
        "Read sections of that file with read_file (startLine/maxLines), or search it with grep_file, rather than running the tool again.";

    /// <summary>Whether this store can save anything: it has a directory to save to.</summary>
    public bool CanSave => _artifactsDir is not null;
}

internal sealed record ToolResultArtifact
{
    [JsonPropertyName("id")]      public string Id      { get; init; } = "";
    [JsonPropertyName("tool")]    public string Tool    { get; init; } = "";
    [JsonPropertyName("hint")]    public string Hint    { get; init; } = "";
    [JsonPropertyName("chars")]   public int    Chars   { get; init; }
    [JsonPropertyName("content")] public string Content { get; init; } = "";
}
