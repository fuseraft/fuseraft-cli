using System.Text.Json;
using System.Text.Json.Serialization;

namespace fuseraft.Core.Bots;

/// <summary>One handoff a team run checked: where it went, the gates on the edge, and whether they passed.</summary>
public sealed class GateRoute
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public List<string> Gates { get; set; } = [];
    public bool Passed { get; set; }
    public string? FailedGate { get; set; }
    public string? Error { get; set; }
    public int Attempt { get; set; }
}

/// <summary>
/// What a team run proved, written to <c>.fuseraft/reports/&lt;name&gt;.json</c> in the workspace so it's committed
/// with the change it's about: which gates every handoff checked, which ones blocked and were fixed, and how the run
/// ended. A reviewer reads it in the pull request, whatever forge holds it.
/// </summary>
public sealed class GateReport
{
    public const string Folder = ".fuseraft/reports";

    public int Version { get; set; } = 1;
    public string? Item { get; set; }
    public string Bot { get; set; } = string.Empty;
    public string Team { get; set; } = string.Empty;
    /// <summary>The team file's digest as enabled: the same team, gates included, the bot was trusted with.</summary>
    public string? TeamDigest { get; set; }
    public string Task { get; set; } = string.Empty;
    public string? Session { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    public int Turns { get; set; }
    public long Tokens { get; set; }
    /// <summary>The agent whose handoff to end passed its gates; null when the flow didn't end.</summary>
    public string? FinishedBy { get; set; }
    /// <summary>The gates on the handoff that ended the flow: what "done" was checked against.</summary>
    public List<string> FinalGates { get; set; } = [];
    public List<GateRoute> Routes { get; set; } = [];
    public string? Fuseraft { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        WriteIndented          = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // A file people read on the branch, never put in a page: quotes and < > stay as written.
        Encoder                = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json) + "\n";

    public static GateReport? Parse(string json)
    {
        try { return JsonSerializer.Deserialize<GateReport>(json, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The report's file name: the item's id, or the bot, run and team run's number.</summary>
    public static string FileName(string? item, string bot, string runId, int index) =>
        item is not null ? $"{item}.json" : $"{bot}-{runId}-{index}.json";

    /// <summary>One line for a person or a bot: how it ended and what the gates said.</summary>
    public string Summary()
    {
        var blocked = Routes.Count(r => !r.Passed);
        var end = FinishedBy is not null
            ? $"ended by {FinishedBy}" + (FinalGates.Count > 0 ? $" with {string.Join(", ", FinalGates)} passing" : " (no gates on the last handoff)")
            : "the flow didn't end";
        return $"{Outcome}: {end}; {Routes.Count(r => r.Passed)} handoff(s) passed their gates, {blocked} blocked and corrected.";
    }
}
