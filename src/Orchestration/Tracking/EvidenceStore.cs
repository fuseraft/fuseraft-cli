using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using fuseraft.Core;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Storage;
using Microsoft.Extensions.Logging;

namespace fuseraft.Orchestration.Tracking;

/// <summary>
/// Manages the structured evidence graph: a typed, queryable log of every observable
/// action taken during a session.
///
/// <para>
/// <see cref="ChangeTracker"/> calls <see cref="RecordAsync"/> after each agent turn to
/// add typed nodes. Evidence contracts query the store directly via the
/// <see cref="QueryNodes"/> method, which is richer than scanning the flat
/// <c>changes.json</c> format.
/// </para>
///
/// <para>
/// The graph is persisted to the session's own <c>evidence.json</c> and loaded
/// lazily on first query so sessions that do not use evidence contracts incur no overhead.
/// </para>
/// </summary>
public sealed class EvidenceStore
{
    private readonly string _graphTemplate;
    private readonly ILogger<EvidenceStore>? _logger;
    private JsonFileStore<EvidenceGraph>? _store;
    private string? _sessionId;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public EvidenceStore(string graphPath, ILogger<EvidenceStore>? logger = null)
    {
        _graphTemplate = graphPath;
        _logger        = logger;
        if (!SessionPath.NamesSession(graphPath))
            _store = new JsonFileStore<EvidenceGraph>(graphPath, JsonOpts, logger, nameof(EvidenceStore));
    }

    /// <summary>Where releases before v1.65.0 kept every session's graph; a session's own nodes are copied from it once.</summary>
    public string? LegacyGraphPath { get; init; }

    /// <summary>The file this session's graph is in; null until a session is bound when the path names one.</summary>
    public string? GraphPath => _store?.Path;

    /// <summary>
    /// Binds the session whose nodes this store records and answers with. When the path names a session, each session
    /// has its own file. Call at session startup, after the checkpoint is established.
    /// </summary>
    public Task SetSessionIdAsync(string sessionId, CancellationToken ct = default)
    {
        if (SessionPath.NamesSession(_graphTemplate) && (_store is null || !string.Equals(_sessionId, sessionId, StringComparison.Ordinal)))
            _store = new JsonFileStore<EvidenceGraph>(SessionPath.Require(_graphTemplate, sessionId, nameof(EvidenceStore)), JsonOpts, _logger, nameof(EvidenceStore));
        _sessionId = sessionId;
        var legacy = LegacyGraphPath is { } template ? SessionPath.Resolve(template, sessionId) : null;
        return Store.WithLockAsync(graph =>
        {
            // Brought across once the old graph could be read; see ChangeTracker.SetSessionIdAsync.
            if (!graph.LegacyImported && legacy is not null && !string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(Store.Path), StringComparison.Ordinal)
                && LegacyGraph(legacy, sessionId) is { } imported)
            {
                var late = graph.Nodes.Count > 0;
                var known = graph.Nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
                var nodes = imported.Nodes.Where(n => !known.Contains(n.Id))
                    .Select(n => late && n.Seq is { } seq ? n with { Seq = seq - ChangeTracker.LateImportShift } : n);
                var edges = imported.Edges.Where(e => !graph.Edges.Contains(e));
                graph = graph with { Nodes = [.. nodes, .. graph.Nodes], Edges = [.. edges, .. graph.Edges], LegacyImported = true };
            }
            return Task.FromResult((graph with { ActiveSessionId = sessionId }, true));
        }, ct);
    }

    private JsonFileStore<EvidenceGraph> Store =>
        _store ?? throw new InvalidOperationException($"EvidenceStore: '{_graphTemplate}' names a session, and none is bound yet.");

    // A store whose session isn't bound yet has nothing to answer with.
    private Task<EvidenceGraph> LoadAsync(CancellationToken ct) =>
        _store is null ? Task.FromResult(new EvidenceGraph()) : _store.LoadAsync(ct);

    private EvidenceGraph? LegacyGraph(string legacyPath, string sessionId)
    {
        try
        {
            if (!File.Exists(legacyPath)) return new EvidenceGraph();
            var old = JsonSerializer.Deserialize<EvidenceGraph>(File.ReadAllText(legacyPath), JsonOpts) ?? new EvidenceGraph();
            var mine = old.Nodes.Where(n => string.Equals(n.SessionId, sessionId, StringComparison.Ordinal)).ToList();
            var ids = mine.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            return new EvidenceGraph { Nodes = mine, Edges = [.. old.Edges.Where(e => ids.Contains(e.From) && ids.Contains(e.To))] };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "EvidenceStore: couldn't read the pre-v1.65.0 graph '{Path}' for session {SessionId}; its nodes come across on a later resume.", legacyPath, sessionId);
            return null;
        }
    }

    /// <summary>
    /// Appends a batch of evidence nodes (produced from one agent turn) to the graph,
    /// and optionally adds edges between related nodes.
    /// </summary>
    public Task RecordAsync(
        IReadOnlyList<EvidenceNode> nodes,
        IReadOnlyList<EvidenceEdge>? edges = null,
        CancellationToken ct = default)
    {
        if (nodes.Count == 0) return Task.CompletedTask;

        return Store.WithLockAsync(graph =>
        {
            var updatedNodes = new List<EvidenceNode>(graph.Nodes);
            updatedNodes.AddRange(nodes);

            var updatedEdges = new List<EvidenceEdge>(graph.Edges);
            if (edges is not null) updatedEdges.AddRange(edges);

            return Task.FromResult((graph with { Nodes = updatedNodes, Edges = updatedEdges }, true));
        }, ct);
    }

    /// <summary>Removes session <paramref name="sessionId"/>'s nodes that match <paramref name="drop"/>, and every edge that touches one.</summary>
    public Task ForgetAsync(string sessionId, Func<EvidenceNode, bool> drop, CancellationToken ct = default) =>
        Store.WithLockAsync(graph =>
        {
            var gone = graph.Nodes
                .Where(n => string.Equals(n.SessionId, sessionId, StringComparison.Ordinal) && drop(n))
                .Select(n => n.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (gone.Count == 0) return Task.FromResult((graph, false));
            return Task.FromResult((graph with
            {
                Nodes = [.. graph.Nodes.Where(n => !gone.Contains(n.Id))],
                Edges = [.. graph.Edges.Where(e => !gone.Contains(e.From) && !gone.Contains(e.To))],
            }, true));
        }, ct);

    // Query API

    /// <summary>
    /// Returns all nodes that satisfy <paramref name="predicate"/>, filtered to the
    /// current session when a session ID has been stamped.
    /// </summary>
    public async Task<IReadOnlyList<EvidenceNode>> QueryNodes(
        Func<EvidenceNode, bool> predicate,
        CancellationToken ct = default)
    {
        var graph = await LoadAsync(ct);
        // Prefer this instance's own stamped session over the shared file's ActiveSessionId:
        // the file is one on-disk graph shared by every EvidenceStore instance ever pointed at
        // this path (e.g. successive eval-suite cases against the same project), so its
        // ActiveSessionId reflects whichever instance most recently called SetSessionIdAsync —
        // not necessarily this one. Falling back to it only when this instance was never
        // stamped preserves the original behavior for read-only callers.
        var sid = _sessionId ?? graph.ActiveSessionId;
        var source = sid is not null
            ? graph.Nodes.Where(n => string.Equals(n.SessionId, sid, StringComparison.Ordinal))
            : (IEnumerable<EvidenceNode>)graph.Nodes;

        return source.Where(predicate).ToList();
    }

    /// <summary>
    /// Returns all edges that connect nodes matching the given relation.
    /// </summary>
    public async Task<IReadOnlyList<EvidenceEdge>> QueryEdges(
        string relation,
        CancellationToken ct = default)
    {
        var graph = await LoadAsync(ct);
        return graph.Edges
            .Where(e => string.Equals(e.Relation, relation, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Returns the set of file paths written during the current session.
    /// </summary>
    public async Task<IReadOnlySet<string>> GetWrittenFilePathsAsync(CancellationToken ct = default)
    {
        var nodes = await QueryNodes(
            n => string.Equals(n.NodeType, "FileWrite", StringComparison.OrdinalIgnoreCase)
              && !string.IsNullOrWhiteSpace(n.Path),
            ct);

        return nodes
            .Select(n => n.Path!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns all shell commands that succeeded (ExitCode == 0) during the current session.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetSucceededCommandsAsync(CancellationToken ct = default)
    {
        var nodes = await QueryNodes(
            n => string.Equals(n.NodeType, "CommandRun", StringComparison.OrdinalIgnoreCase)
              && n.ExitCode == 0
              && !string.IsNullOrWhiteSpace(n.Command),
            ct);

        return nodes.Select(n => n.Command!).ToList();
    }

    /// <summary>Commands run in the current session, whatever their exit code.</summary>
    public async Task<IReadOnlyList<string>> GetRunCommandsAsync(CancellationToken ct = default)
    {
        var nodes = await QueryNodes(
            n => string.Equals(n.NodeType, "CommandRun", StringComparison.OrdinalIgnoreCase)
              && !string.IsNullOrWhiteSpace(n.Command),
            ct);

        return nodes.Select(n => n.Command!).ToList();
    }

    /// <summary>
    /// Returns all TestResult nodes from the current session.
    /// </summary>
    public async Task<IReadOnlyList<EvidenceNode>> GetTestResultsAsync(CancellationToken ct = default) =>
        await QueryNodes(
            n => string.Equals(n.NodeType, "TestResult", StringComparison.OrdinalIgnoreCase),
            ct);

    /// <summary>
    /// Returns all symbol-dependency nodes related to <paramref name="filePath"/>:
    /// every <c>SymbolDefinition</c> node whose <c>Path</c> matches the file, plus
    /// every <c>SymbolReference</c> node where the reference site (<c>Path</c>) or the
    /// definition site (<c>TargetFile</c>) matches the file.
    /// Not session-scoped — symbol nodes written by the Archaeologist persist across
    /// sessions and remain valid for the lifetime of the discovery brief.
    /// </summary>
    public async Task<IReadOnlyList<EvidenceNode>> QuerySymbolDependenciesAsync(
        string filePath,
        CancellationToken ct = default)
    {
        var graph = await LoadAsync(ct);
        return graph.Nodes
            .Where(n =>
                (string.Equals(n.NodeType, "SymbolDefinition", StringComparison.OrdinalIgnoreCase)
                    && PathsMatch(n.Path, filePath)) ||
                (string.Equals(n.NodeType, "SymbolReference", StringComparison.OrdinalIgnoreCase)
                    && (PathsMatch(n.Path, filePath) || PathsMatch(n.TargetFile, filePath))))
            .ToList();
    }

    /// <summary>
    /// Returns the distinct file paths where a <c>SymbolDefinition</c> node for
    /// <paramref name="symbolName"/> was recorded. Used by <c>ChangeTracker</c> to populate
    /// <c>TargetFile</c> on <c>SymbolReference</c> nodes without a separate lookup argument.
    /// </summary>
    public async Task<IReadOnlyList<string>> FindDefinitionFilesAsync(
        string symbolName,
        CancellationToken ct = default)
    {
        var graph = await LoadAsync(ct);
        return graph.Nodes
            .Where(n =>
                string.Equals(n.NodeType, "SymbolDefinition", StringComparison.OrdinalIgnoreCase)
                && string.Equals(n.SymbolName, symbolName, StringComparison.OrdinalIgnoreCase)
                && n.Path is not null)
            .Select(n => n.Path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Simple path equivalence: matches on equal, suffix, or prefix normalization.
    private static bool PathsMatch(string? a, string? b)
    {
        if (a is null || b is null) return false;
        a = a.Replace('\\', '/').TrimStart('.', '/');
        b = b.Replace('\\', '/').TrimStart('.', '/');
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || a.EndsWith("/" + b, StringComparison.OrdinalIgnoreCase)
            || b.EndsWith("/" + a, StringComparison.OrdinalIgnoreCase);
    }

    // Helpers

    internal static string? HashContent(string? content)
    {
        if (content is null) return null;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(bytes)[..16]; // first 16 hex chars is enough
    }

}
