using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace fuseraft.Core.Bots;

/// <summary>Ceilings on what any bot may spend; a bot's own budget can be lower, never higher.</summary>
public sealed record OrgBudget(int? MaxWakesPerDay, int? MaxMinutes, long? MaxTokens, long? MaxTokensPerDay, int? MaxTeamMinutes, int? MaxParallel)
{
    public BotBudget Cap(BotBudget b) => new(
        Math.Min(b.MaxWakesPerDay, MaxWakesPerDay ?? int.MaxValue), b.MaxAudits,
        Math.Min(b.MaxMinutes, MaxMinutes ?? int.MaxValue),
        Math.Min(b.MaxTokens, MaxTokens ?? long.MaxValue),
        Math.Min(b.MaxTokensPerDay, MaxTokensPerDay ?? long.MaxValue))
    {
        MaxTeamMinutes = Math.Min(b.MaxTeamMinutes, MaxTeamMinutes ?? int.MaxValue),
        MaxItemMinutes = b.MaxItemMinutes,
        MaxParallel    = Math.Min(b.MaxParallel, MaxParallel ?? int.MaxValue),
    };
}

/// <summary>
/// The organization's policy: what platform engineering sets once for every project on a machine, in a file projects
/// don't hold (<c>/etc/fuseraft/policy.yaml</c>, <c>%ProgramData%\fuseraft\policy.yaml</c>, or <c>FUSERAFT_POLICY</c>).
/// Bots and team files can tighten it, never loosen it: its deny and ask rules hold whatever a bot allows, its budget
/// is a ceiling, and every team's handoff to <c>end</c> checks its gates. A policy that doesn't load stops bots and
/// team runs rather than letting them run without it.
/// </summary>
public sealed record OrgPolicy(
    string Path,
    IReadOnlyList<string> Deny,
    IReadOnlyList<string> Ask,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Approvers,
    bool AllowAnyShell,
    OrgBudget Budget,
    IReadOnlyList<string> EndRequires)
{
    public const string EnvVar = "FUSERAFT_POLICY";

    // Set by a test for its own async flow only, so tests running side by side don't see each other's policy.
    internal static readonly AsyncLocal<string?> PathForTests = new();

    /// <summary>Where the policy is read from: <see cref="EnvVar"/>, or the machine-wide file.</summary>
    public static string DefaultPath =>
        PathForTests.Value is { } t ? t
        : Environment.GetEnvironmentVariable(EnvVar) is { Length: > 0 } p ? p
        : OperatingSystem.IsWindows()
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "fuseraft", "policy.yaml")
            : "/etc/fuseraft/policy.yaml";

    private static readonly object Gate = new();
    private static (string Path, DateTime Stamp, OrgPolicy? Policy, string? Problem)? _cached;

    /// <summary>The policy in force: null when there's none. Throws <see cref="InvalidOperationException"/> when it doesn't load.</summary>
    public static OrgPolicy? Current()
    {
        var path = DefaultPath;
        var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        lock (Gate)
        {
            if (_cached is not { } c || c.Path != path || c.Stamp != stamp)
            {
                OrgPolicy? policy = null;
                string? problem = null;
                if (stamp != DateTime.MinValue)
                {
                    var problems = new List<string>();
                    try { policy = Parse(path, File.ReadAllText(path), problems); }
                    catch (IOException ex) { problems.Add($"could not be read ({ex.Message})"); }
                    catch (UnauthorizedAccessException ex) { problems.Add($"could not be read ({ex.Message})"); }
                    if (problems.Count > 0) { policy = null; problem = string.Join("; ", problems); }
                }
                _cached = (path, stamp, policy, problem);
            }
            if (_cached.Value.Problem is { } p)
                throw new InvalidOperationException($"The organization policy at {path} doesn't load: {p}. Nothing it governs runs until it's fixed.");
            return _cached.Value.Policy;
        }
    }

    /// <summary>Why the policy can't be used, or null when it loads (or there is none).</summary>
    public static string? Problem()
    {
        try { Current(); return null; }
        catch (InvalidOperationException ex) { return ex.Message; }
    }

    private static readonly string[] Top = ["version", "bots", "teams"];
    private static readonly string[] BotFields = ["deny", "ask", "approvers", "allowAnyShell", "budget"];
    private static readonly string[] BudgetFields = ["maxWakesPerDay", "maxMinutes", "maxTokens", "maxTokensPerDay", "maxTeamMinutes", "maxParallel"];
    private static readonly Regex ApproverPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._@-]{0,99}$", RegexOptions.Compiled);

    /// <summary>Parses a policy file. Strict, like a bot file: an unknown field is an error, not a rule nobody enforces.</summary>
    public static OrgPolicy? Parse(string path, string yaml, List<string> problems)
    {
        Dictionary<string, object?> root;
        try { root = Map(new DeserializerBuilder().Build().Deserialize<object>(yaml)) ?? []; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            problems.Add($"invalid YAML ({ex.Message.Split('\n')[0].Trim()})");
            return null;
        }
        Unknown(root, Top, "", problems);
        if (Get(root, "version") is { } v && v.ToString() != "1") problems.Add($"version {v} isn't one this fuseraft reads (1)");

        var bots  = Map(Get(root, "bots")) ?? [];
        var teams = Map(Get(root, "teams")) ?? [];
        Unknown(bots, BotFields, "bots.", problems);
        Unknown(teams, ["endRequires"], "teams.", problems);

        List<string> Rules(string field)
        {
            var rules = List(Get(bots, field));
            foreach (var r in rules.Where(r => BotApprovalRule.Parse(r, paths: true) is null))
                problems.Add($"bots.{field}: '{r}' is not a rule (a tool name, 'shell', 'shell: <command prefix>' or 'path: <glob>')");
            return rules;
        }
        var deny = Rules("deny");
        var ask  = Rules("ask");

        var approvers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (rule, who) in Map(Get(bots, "approvers")) ?? [])
        {
            var asked = ask.FirstOrDefault(a => a.Trim() == rule.Trim());
            if (asked is null) { problems.Add($"bots.approvers: '{rule}' isn't one of bots.ask"); continue; }
            var names = List(who);
            if (names.Count == 0 || names.Any(n => !ApproverPattern.IsMatch(n))) problems.Add($"bots.approvers: '{rule}' must name users or crew roles");
            approvers[asked] = names;
        }

        var anyShell = true;
        if (Get(bots, "allowAnyShell") is { } a)
        {
            if (bool.TryParse(a.ToString(), out var b)) anyShell = b;
            else problems.Add($"bots.allowAnyShell '{a}' must be true or false");
        }

        var budgetMap = Map(Get(bots, "budget")) ?? [];
        Unknown(budgetMap, BudgetFields, "bots.budget.", problems);
        long? Num(string key, long max)
        {
            if (Get(budgetMap, key) is not { } raw) return null;
            if (long.TryParse(raw.ToString()?.Replace("_", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= max) return n;
            problems.Add($"bots.budget.{key} '{raw}' must be a whole number from 1 to {max:N0}");
            return null;
        }
        var budget = new OrgBudget((int?)Num("maxWakesPerDay", 1440), (int?)Num("maxMinutes", 1440), Num("maxTokens", 1_000_000_000),
            Num("maxTokensPerDay", 10_000_000_000), (int?)Num("maxTeamMinutes", 1440), (int?)Num("maxParallel", 8));

        var endRequires = List(Get(teams, "endRequires"));
        return problems.Count > 0 ? null : new OrgPolicy(path, deny, ask, approvers, anyShell, budget, endRequires);
    }

    private static object? Get(Dictionary<string, object?> map, string key) =>
        map.FirstOrDefault(kv => kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;

    private static Dictionary<string, object?>? Map(object? raw) =>
        raw is IDictionary<object, object?> m ? m.ToDictionary(kv => kv.Key.ToString() ?? "", kv => kv.Value, StringComparer.OrdinalIgnoreCase) : null;

    private static List<string> List(object? raw) => raw switch
    {
        null => [],
        string s => [s.Trim()],
        IEnumerable<object> xs => [.. xs.Select(x => x?.ToString()?.Trim() ?? "").Where(x => x.Length > 0)],
        _ => [],
    };

    private static void Unknown(Dictionary<string, object?> map, string[] known, string prefix, List<string> problems)
    {
        foreach (var k in map.Keys.Where(k => !known.Contains(k, StringComparer.OrdinalIgnoreCase)))
            problems.Add($"unknown field '{prefix}{k}' ({string.Join(", ", known)})");
    }

    /// <summary>The policy's lines for <c>fuseraft policy</c>.</summary>
    public IEnumerable<string> Describe()
    {
        if (Deny.Count > 0) yield return $"Bots are refused: {string.Join(", ", Deny)}";
        if (Ask.Count > 0) yield return $"Bots ask a person for: {string.Join(", ", Ask.Select(a => Approvers.TryGetValue(a, out var w) ? $"{a} (approved by {string.Join(", ", w)})" : a))}";
        if (!AllowAnyShell) yield return "No bot may allow any shell command: only commands by prefix.";
        var caps = new List<string>();
        if (Budget.MaxWakesPerDay is { } w) caps.Add($"{w} wakes a day");
        if (Budget.MaxMinutes is { } m) caps.Add($"{m} minutes a wake");
        if (Budget.MaxTokens is { } t) caps.Add($"{t:N0} tokens a wake");
        if (Budget.MaxTokensPerDay is { } td) caps.Add($"{td:N0} tokens a day");
        if (Budget.MaxTeamMinutes is { } tm) caps.Add($"{tm} minutes a team run");
        if (Budget.MaxParallel is { } p) caps.Add($"{p} parallel wakes");
        if (caps.Count > 0) yield return $"At most, per bot: {string.Join(", ", caps)}";
        if (EndRequires.Count > 0) yield return $"Every team's handoff to end checks: {string.Join(", ", EndRequires)}";
    }

    /// <summary>
    /// Why a team breaks the policy, or null: each edge to <c>end</c> (named by where it is) must check every gate of
    /// <see cref="EndRequires"/>, by its name.
    /// </summary>
    public string? CheckTeam(IEnumerable<(string At, IReadOnlyList<string> Gates)> endEdges)
    {
        foreach (var (at, gates) in endEdges)
        {
            var missing = EndRequires.Where(r => !gates.Any(g => g.Equals(r, StringComparison.OrdinalIgnoreCase)
                                                            || g.StartsWith(r + " ", StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count > 0)
                return $"{at}: the organization policy ({Path}) requires every handoff to end to check {string.Join(", ", EndRequires)}; add {string.Join(", ", missing)} to its requires.";
        }
        return null;
    }
}
