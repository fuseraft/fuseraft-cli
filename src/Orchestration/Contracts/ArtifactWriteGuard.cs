using System.Text.Json;
using fuseraft.Core.Models.Config;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace fuseraft.Orchestration.Contracts;

/// <summary>
/// Keeps the artifacts gates read from losing the fields they read. A tool call that leaves one without a
/// required field gets an error naming the fields, and a previous version that had them is put back.
/// </summary>
// Without it, a writer's bad overwrite (one run's Planner wrote a critique over its own brief) surfaced
// only at a later agent's gate, which that agent couldn't fix: it doesn't own the artifact.
public sealed class ArtifactWriteGuard
{
    private readonly Dictionary<string, SortedSet<string>> _byTemplate;
    private volatile Dictionary<string, SortedSet<string>> _required;
    private readonly SemaphoreSlim _writes = new(1, 1);

    private ArtifactWriteGuard(Dictionary<string, SortedSet<string>> byTemplate)
    {
        _byTemplate = byTemplate;
        _required = Resolve(byTemplate, null);
    }

    /// <summary>Guards the artifacts of <paramref name="sessionId"/>: a serve build's paths keep <c>{session_id}</c> until a task binds one.</summary>
    public void SetSessionId(string sessionId) => _required = Resolve(_byTemplate, sessionId);

    // Paths naming a session are left out until one is bound.
    private static Dictionary<string, SortedSet<string>> Resolve(Dictionary<string, SortedSet<string>> byTemplate, string? sessionId)
    {
        var resolved = new Dictionary<string, SortedSet<string>>(PathComparer);
        foreach (var (template, fields) in byTemplate)
        {
            if (sessionId is null && template.Contains("{session_id}", StringComparison.Ordinal)) continue;
            var full = Path.GetFullPath(sessionId is null ? template : fuseraft.Core.FuseraftPaths.ExpandSessionId(template, sessionId));
            if (!resolved.TryGetValue(full, out var all)) resolved[full] = all = new(StringComparer.Ordinal);
            all.UnionWith(fields);
        }
        return resolved;
    }

    /// <summary>Builds a guard for the fields <paramref name="contracts"/> read; null when no gate reads a field.</summary>
    public static ArtifactWriteGuard? For(IEnumerable<ContractConfig>? contracts, string? defaultBriefPath)
    {
        var required = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        void Need(string? path, string? field)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(field)) return;
            if (!required.TryGetValue(path, out var fields)) required[path] = fields = new(StringComparer.Ordinal);
            fields.Add(field);
        }

        foreach (var pred in contracts?.SelectMany(c => c.Requires) ?? [])
        {
            Need(pred.Source, pred.Field);
            if (pred.PatternField is not null) Need(pred.PatternSource ?? defaultBriefPath, pred.PatternField);
            if (pred.Type == "Shape" && pred.Shape is not null && pred.Path is not null)
            {
                try
                {
                    using var shape = JsonDocument.Parse(pred.Shape);
                    if (shape.RootElement.ValueKind == JsonValueKind.Object)
                        foreach (var prop in shape.RootElement.EnumerateObject())
                            if (!(prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString()!.EndsWith('?')))
                                Need(pred.Path, prop.Name);
                }
                catch (JsonException) { }
            }
        }
        return required.Count > 0 ? new ArtifactWriteGuard(required) : null;
    }

    /// <summary>Wraps <paramref name="agent"/> so every tool call that may write is checked.</summary>
    public AIAgent WrapAgent(AIAgent agent) =>
        agent.AsBuilder().Use((_, ctx, next, ct) => GuardAsync(ctx, next, ct)).Build();

    internal async ValueTask<object?> GuardAsync(
        FunctionInvocationContext context,
        Func<FunctionInvocationContext, CancellationToken, ValueTask<object?>> next,
        CancellationToken ct)
    {
        if (!MayWrite(context.Function.Name)) return await next(context, ct);

        // Serialized: two writes of one artifact in a single reply ran at once and the bad one won.
        await _writes.WaitAsync(ct);
        try
        {
            var required = _required;
            var before = required.Keys.ToDictionary(p => p, Read, PathComparer);
            var result = await next(context, ct);

            var problems = new List<string>();
            foreach (var (path, fields) in required)
            {
                var after = Read(path);
                if (after is null || after == before[path]) continue;
                var missing = Missing(after, fields);
                if (missing is null) continue;

                var kept = before[path] is { } previous && Missing(previous, fields) is null;
                if (kept) await File.WriteAllTextAsync(path, before[path], ct);
                problems.Add(Describe(path, fields, missing, kept));
            }

            if (problems.Count == 0) return result;
            return string.Join("\n\n", problems) + (result is null ? "" : $"\n\nTool output:\n{result}");
        }
        finally
        {
            _writes.Release();
        }
    }

    // Read-only tools skip the check (and the lock), so they still run in parallel.
    private static bool MayWrite(string name)
    {
        var n = name.Replace("_", "");
        return n.Contains("write", StringComparison.OrdinalIgnoreCase)
            || n.Contains("patch", StringComparison.OrdinalIgnoreCase)
            || n.Contains("move", StringComparison.OrdinalIgnoreCase)
            || n.Contains("copy", StringComparison.OrdinalIgnoreCase)
            || n.Contains("delete", StringComparison.OrdinalIgnoreCase)
            || n.Contains("shell", StringComparison.OrdinalIgnoreCase)
            || n.Contains("script", StringComparison.OrdinalIgnoreCase)
            || n.Contains("git", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
    }

    /// <summary>The required fields <paramref name="json"/> lacks: all of them when it isn't a JSON object, null when none.</summary>
    internal static List<string>? Missing(string json, IEnumerable<string> fields)
    {
        try
        {
            using var doc = JsonDocument.Parse(ContractEngine.TryUnwrapDoubleSerializedJson(json));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return [.. fields];
            var root = doc.RootElement;
            var missing = fields.Where(f =>
                !(root.TryGetProperty(f, out var v) || root.TryGetProperty(f.ToLowerInvariant(), out v))
                || v.ValueKind == JsonValueKind.Null).ToList();
            return missing.Count > 0 ? missing : null;
        }
        catch (JsonException) { return [.. fields]; }
    }

    private static string Describe(string path, SortedSet<string> fields, List<string> missing, bool kept)
    {
        var name = Path.GetFileName(path);
        var head = kept
            ? $"[ERROR] That call would have left {name} without {string.Join(", ", missing)}, which the flow's gates read. The previous version is kept."
            : $"[WARNING] {name} was written without {string.Join(", ", missing)}, which the flow's gates read; the handoff will fail until it has them.";
        return head + "\n" +
               $"1. Write {name} as one JSON object with every field: {string.Join(", ", fields)}.\n" +
               "2. Write it once, with its whole content; another file goes to its own path.";
    }

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
}
