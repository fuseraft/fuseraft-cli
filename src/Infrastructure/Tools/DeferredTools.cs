using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;

namespace fuseraft.Infrastructure.Tools;

/// <summary>
/// Keeps the schemas of a large set of tools (an MCP server's) out of every request until the model asks for them with
/// <c>find_tools</c>. A loaded tool joins the request in flight, so the model can call it in the same turn.
/// </summary>
public sealed class DeferredTools(Func<AIFunction, AIFunction>? wrapFinder = null)
{
    public const string FinderName = "find_tools";

    /// <summary>Deferrable tools above this many are deferred; at or below it, every tool is sent.</summary>
    public const int DefaultThreshold = 20;

    public const int DefaultMaxResults = 5;
    public const int MaxResultsLimit = 20;

    private const int MaxDescriptionChars = 200;
    private const int MaxNamesListed = 100;

    private readonly Lock _lock = new();
    private readonly List<string> _loaded = [];
    private List<(AIFunction Tool, string Source)> _deferrable = [];
    private AIFunction? _finder;
    private string? _finderDescription;

    /// <summary>0 or less never defers.</summary>
    public int Threshold { get; set; } = DefaultThreshold;

    /// <summary>Called after <c>find_tools</c> loads a tool, so the owner can rebuild what it sends next turn.</summary>
    public Action? OnLoaded { get; set; }

    /// <summary>Names loaded so far, in the order they were loaded.</summary>
    public IReadOnlyList<string> Loaded
    {
        get { lock (_lock) return [.. _loaded]; }
    }

    /// <summary>Whether the last <see cref="Select"/> deferred anything.</summary>
    public bool Active
    {
        get { lock (_lock) return _deferrable.Count > 0; }
    }

    /// <summary>The deferred tools not loaded yet, as of the last <see cref="Select"/>.</summary>
    public IReadOnlyList<(string Name, string Source)> Unloaded
    {
        get
        {
            lock (_lock)
                return [.. _deferrable.Where(t => !IsLoaded(t.Tool.Name)).Select(t => (t.Tool.Name, t.Source))];
        }
    }

    /// <summary>
    /// The tools one request sends. A tool with a null source is never deferred. When more than <see cref="Threshold"/>
    /// have a source, those are left out except the ones already loaded, and <c>find_tools</c> is added: never-deferred
    /// tools first, then <c>find_tools</c>, then loaded tools in load order, so a load only appends to the request.
    /// </summary>
    public List<AIFunction> Select(IReadOnlyList<(AIFunction Tool, string? Source)> tools)
    {
        var deferrable = tools.Where(t => t.Source is not null).Select(t => (t.Tool, Source: t.Source!)).ToList();
        lock (_lock)
        {
            if (Threshold <= 0 || deferrable.Count <= Threshold)
            {
                _deferrable = [];
                return [.. tools.Select(t => t.Tool)];
            }
            _deferrable = deferrable;
            var result = tools.Where(t => t.Source is null).Select(t => t.Tool).ToList();
            result.Add(Finder(deferrable));
            result.AddRange(LoadedToolsLocked());
            return result;
        }
    }

    /// <summary>The loaded tools, in load order, as of the last <see cref="Select"/>.</summary>
    public List<AIFunction> LoadedTools()
    {
        lock (_lock) return LoadedToolsLocked();
    }

    private List<AIFunction> LoadedToolsLocked() =>
        [.. _loaded.Select(name => _deferrable.FirstOrDefault(t => Same(t.Tool.Name, name)).Tool).OfType<AIFunction>()];

    /// <summary>Marks tools loaded without a search: the deferred tools a restored conversation already called.</summary>
    public void MarkLoaded(IEnumerable<string> names)
    {
        lock (_lock)
            foreach (var name in names)
                if (!IsLoaded(name))
                    _loaded.Add(name);
    }

    /// <summary>Forgets every loaded tool, for a new chat.</summary>
    public void Reset()
    {
        lock (_lock) _loaded.Clear();
    }

    /// <summary>
    /// Searches the deferred tools and loads the matches. <paramref name="query"/> is keywords, or
    /// <c>select:a,b</c> for exact names.
    /// </summary>
    public string Find(string query, int maxResults = DefaultMaxResults)
    {
        query = (query ?? "").Trim();
        maxResults = Math.Clamp(maxResults, 1, MaxResultsLimit);
        List<(AIFunction Tool, string Source)> matches;
        List<string> missing = [];
        List<AIFunction> newlyLoaded = [];
        List<(AIFunction Tool, string Source)> all;
        lock (_lock)
        {
            all = _deferrable;
            if (all.Count == 0)
                return "Every tool is already loaded; call it directly.";
            if (query.Length == 0)
                return $"Give keywords for what you need, or select:name1,name2 to load exact names.\n\n{ListNames(all)}";

            if (query.StartsWith("select:", StringComparison.OrdinalIgnoreCase))
            {
                matches = [];
                foreach (var name in query["select:".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (all.FirstOrDefault(t => Same(t.Tool.Name, name)) is { Tool: not null } hit)
                    {
                        if (!matches.Contains(hit)) matches.Add(hit);
                    }
                    else missing.Add(name);
                }
            }
            else
            {
                matches = Search(all, query).Take(maxResults).ToList();
            }

            foreach (var (tool, _) in matches)
                if (!IsLoaded(tool.Name))
                {
                    _loaded.Add(tool.Name);
                    newlyLoaded.Add(tool);
                }
        }

        if (newlyLoaded.Count > 0)
        {
            AddToRequestInFlight(newlyLoaded);
            OnLoaded?.Invoke();
        }

        var sb = new StringBuilder();
        if (matches.Count > 0)
        {
            sb.AppendLine($"Loaded {matches.Count} tool{(matches.Count == 1 ? "" : "s")}. Call {(matches.Count == 1 ? "it" : "them")} directly now:");
            foreach (var (tool, source) in matches)
                sb.AppendLine($"- {tool.Name} ({source}): {Shorten(tool.Description)}");
        }
        if (missing.Count > 0)
            sb.AppendLine($"No deferred tool is named: {string.Join(", ", missing)}.");
        if (matches.Count == 0)
        {
            if (missing.Count == 0) sb.AppendLine($"No deferred tool matches \"{query}\".");
            sb.AppendLine();
            sb.Append(ListNames(all));
        }
        return sb.ToString().TrimEnd();
    }

    // FunctionInvokingChatClient reads the in-flight options' tool list before each model call, so a tool added here is
    // sent, and can be invoked, from the next iteration of this same turn.
    private static void AddToRequestInFlight(List<AIFunction> tools)
    {
        if (FunctionInvokingChatClient.CurrentContext?.Options?.Tools is not { IsReadOnly: false } inFlight) return;
        lock (inFlight)
            foreach (var tool in tools)
                if (!inFlight.Any(t => Same(t.Name, tool.Name)))
                    inFlight.Add(tool);
    }

    private static IEnumerable<(AIFunction Tool, string Source)> Search(List<(AIFunction Tool, string Source)> all, string query)
    {
        var terms = query.ToLowerInvariant()
            .Split([' ', '\t', ',', '_', '-', '.', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Distinct()
            .ToArray();
        var whole = query.Trim().ToLowerInvariant();
        return all
            .Select((t, i) => (t, i, Score: Score(t.Tool, t.Source, terms, whole)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.i)
            .Select(x => x.t);
    }

    private static int Score(AIFunction tool, string source, string[] terms, string whole)
    {
        var name = tool.Name.ToLowerInvariant();
        var description = (tool.Description ?? "").ToLowerInvariant();
        var server = source.ToLowerInvariant();
        var score = name == whole ? 10 : 0;
        foreach (var term in terms)
        {
            if (name.Contains(term)) score += 3;
            if (description.Contains(term)) score += 1;
            if (server.Contains(term)) score += 1;
        }
        return score;
    }

    private AIFunction Finder(List<(AIFunction Tool, string Source)> deferrable)
    {
        var sources = deferrable.Select(t => t.Source).Distinct(StringComparer.Ordinal).ToList();
        var description =
            $"Find and load tools whose schemas aren't sent yet: {deferrable.Count} more tools from " +
            $"{(sources.Count == 1 ? "the MCP server" : "MCP servers")} {string.Join(", ", sources)}. " +
            "Search with keywords for what you need, or pass select:name1,name2 to load exact names. " +
            "A loaded tool can be called right after, in the same turn, and stays loaded for the rest of the chat.";
        if (_finder is not null && description == _finderDescription) return _finder;

        var finder = AIFunctionFactory.Create(
            ([Description("Keywords for the capability you need, or select:name1,name2 to load tools by exact name.")] string query,
             [Description("Most tools to load from a keyword search, 1-20. Default 5.")] int maxResults = DefaultMaxResults) =>
                Find(query, maxResults),
            new AIFunctionFactoryOptions { Name = FinderName, Description = description });
        _finder = wrapFinder?.Invoke(finder) ?? finder;
        _finderDescription = description;
        return _finder;
    }

    private string ListNames(List<(AIFunction Tool, string Source)> all)
    {
        var sb = new StringBuilder("Deferred tools by server:\n");
        var listed = 0;
        foreach (var group in all.GroupBy(t => t.Source))
        {
            var names = group.Select(t => t.Tool.Name + (IsLoaded(t.Tool.Name) ? " (loaded)" : "")).ToList();
            var room = Math.Max(0, MaxNamesListed - listed);
            sb.AppendLine($"- {group.Key}: {string.Join(", ", names.Take(room))}{(names.Count > room ? $", … {names.Count - room} more" : "")}");
            listed += Math.Min(room, names.Count);
        }
        return sb.ToString().TrimEnd();
    }

    private bool IsLoaded(string name) => _loaded.Any(n => Same(n, name));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string? text)
    {
        var line = (text ?? "").ReplaceLineEndings(" ").Trim();
        return line.Length <= MaxDescriptionChars ? line : line[..MaxDescriptionChars].TrimEnd() + "…";
    }
}
