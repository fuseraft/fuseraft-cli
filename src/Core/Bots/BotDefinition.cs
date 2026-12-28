using System.Globalization;
using System.Text.RegularExpressions;
using Cronos;
using YamlDotNet.Serialization;
using fuseraft.Core.Subagents;

namespace fuseraft.Core.Bots;

/// <summary>How a bot's wakes see the project: in place, or on a git worktree of its own.</summary>
public enum BotWorkspace { Shared, Worktree }

/// <summary>What wakes a bot. Exactly one of <see cref="Cron"/> and <see cref="Event"/> is set.</summary>
/// <param name="Cron">A 5-field cron expression, read in the bot's time zone.</param>
/// <param name="Event">An event name from <see cref="BotEvents.Known"/>.</param>
/// <param name="Message">What to tell the bot when this trigger fires, on top of the trigger's own description.</param>
/// <param name="Branch">For <c>ciFailed</c>: the branch to watch (default: the repository's default branch).</param>
/// <param name="Label">For <c>issueOpened</c>: only issues with this label.</param>
public sealed record BotTrigger(string? Cron, string? Event, string? Message, string? Branch, string? Label)
{
    /// <summary>For <c>poll</c>: the command whose output lists the items, run by the shell in the project.</summary>
    public string? Command { get; init; }

    /// <summary>For <c>ciFailed</c> and <c>issueOpened</c>: github (the default), gitlab or azure.</summary>
    public string? Forge { get; init; }

    /// <summary>For <c>poll</c>, <c>ciFailed</c> and <c>issueOpened</c>: the station new items are queued at as work items, instead of waking this bot.</summary>
    public string? Queue { get; init; }

    /// <summary>A stable key for this trigger's bookkeeping in the bot's state.</summary>
    public string Key => Cron is not null ? $"cron:{Cron}"
        : $"event:{Event}:{Branch}:{Label}" + (Command is null ? "" : $":{Command}") + (Forge is null ? "" : $":forge={Forge}") + (Queue is null ? "" : $":queue={Queue}");

    public string Describe() => Cron is not null
        ? $"schedule '{Cron}'"
        : Event switch
        {
            BotEvents.CiFailed    => (Branch is null ? "a failed CI run" : $"a failed CI run on {Branch}") + OnForge,
            BotEvents.IssueOpened => (Label is null ? "a new issue" : $"a new issue labelled '{Label}'") + OnForge,
            BotEvents.Poll        => "new items from a command",
            BotEvents.Mail        => "a message from another bot",
            BotEvents.Work        => "work queued at its station",
            _                     => Event ?? "an event",
        };

    private string OnForge => Forge switch { BotForges.GitLab => " on GitLab", BotForges.Azure => " on Azure DevOps", _ => "" };
}

/// <summary>The forges <c>ciFailed</c> and <c>issueOpened</c> read, each through its own command-line tool.</summary>
public static class BotForges
{
    public const string GitHub = "github";
    public const string GitLab = "gitlab";
    public const string Azure  = "azure";

    public static readonly IReadOnlyList<string> Known = [GitHub, GitLab, Azure];
}

/// <summary>The events a trigger can name.</summary>
public static class BotEvents
{
    public const string CiFailed    = "ciFailed";
    public const string IssueOpened = "issueOpened";
    public const string Mail        = "mail";
    public const string Work        = "work";
    public const string Poll        = "poll";

    public static readonly IReadOnlyList<string> Known = [CiFailed, IssueOpened, Mail, Work, Poll];
}

/// <summary>Limits on what one bot may spend.</summary>
/// <param name="MaxWakesPerDay">Wakes a day, counting every trigger and manual wake.</param>
/// <param name="MaxAudits">Goal audits per wake: how many times one wake may be judged not done and sent back.</param>
/// <param name="MaxMinutes">Wall-clock minutes one wake may run before it is stopped.</param>
/// <param name="MaxTokens">Tokens (input, cached input included, and output) one wake may use before it is stopped.</param>
/// <param name="MaxTokensPerDay">Tokens all of a day's wakes may use; a wake isn't started once they're spent.</param>
public sealed record BotBudget(int MaxWakesPerDay, int MaxAudits, int MaxMinutes, long MaxTokens, long MaxTokensPerDay)
{
    public static readonly BotBudget Default = new(24, 5, 30, 6_000_000, 30_000_000);

    /// <summary>Wall-clock minutes one team run may take. The wake's own clock stops while a team runs.</summary>
    public int MaxTeamMinutes { get; init; } = DefaultTeamMinutes;

    public const int DefaultTeamMinutes = 120;

    /// <summary>Minutes an item may sit with this bot unchanged before it's nudged, and as long again before a person is.</summary>
    public int MaxItemMinutes { get; init; } = DefaultItemMinutes;

    public const int DefaultItemMinutes = 120;

    /// <summary>Wakes that may run side by side, one per work item, each in a worktree of its own. 1 runs one wake at a time.</summary>
    public int MaxParallel { get; init; } = 1;
}

/// <summary>A team file a bot may run with <c>bot_run_team</c>.</summary>
/// <param name="Name">What the bot calls it: the file name without its extension.</param>
/// <param name="Path">The team file's full path, in the project the bot file belongs to.</param>
/// <param name="Digest">A hash of the team file and the markdown agent files it names; null when it couldn't be read.</param>
public sealed record BotTeam(string Name, string Path, string? Digest);

/// <summary>
/// A bot: a long-lived agent with a goal, things that wake it, its own memory and a budget. Defined
/// as a Markdown file in <c>.fuseraft/bots/</c> whose frontmatter uses the subagent vocabulary
/// (<c>description</c>, <c>model</c>, <c>tools</c>) plus the bot's own fields, and whose body is its
/// instructions.
/// </summary>
public sealed record BotDefinition(
    string                 Name,
    string                 Description,
    string                 Goal,
    string                 Instructions,
    string?                Model,
    IReadOnlyList<string>? Tools,
    IReadOnlyList<BotTrigger> Triggers,
    IReadOnlyList<string>  Allow,
    BotBudget              Budget,
    BotWorkspace           Workspace,
    TimeZoneInfo           TimeZone,
    string                 SourcePath,
    bool                   Personal = false)
{
    public bool AllTools => Tools is not null && Tools.Contains(SubagentDefinition.AllToolsWildcard);

    /// <summary><c>approvals.deny</c>: calls refused outright, with nobody asked, whatever else allows them.</summary>
    public IReadOnlyList<string> Deny { get; init; } = [];

    /// <summary><c>approvals.ask</c>: calls a person approves each time, even when an allow rule covers them.</summary>
    public IReadOnlyList<string> Ask { get; init; } = [];

    /// <summary>
    /// <c>approvals.approvers</c>: who may answer each ask rule, by user name or crew role. A shared crew host enforces it;
    /// at a terminal, whoever can run fuseraft in this home answers.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Approvers { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary><c>escalate:</c> the user name or crew role a stuck work item of this bot's goes to; null for anyone.</summary>
    public string? Escalate { get; init; }

    /// <summary><c>teams:</c> the team files the bot may run. Their content is part of what a person enables.</summary>
    public IReadOnlyList<BotTeam> Teams { get; init; } = [];

    /// <summary>The team <paramref name="name"/> names: its name, or its path as written or in full.</summary>
    public BotTeam? FindTeam(string name)
    {
        var n = name.Trim().Replace('\\', '/');
        while (n.StartsWith("./", StringComparison.Ordinal)) n = n[2..];
        return Teams.FirstOrDefault(t => t.Name.Equals(n, StringComparison.OrdinalIgnoreCase))
            ?? Teams.FirstOrDefault(t => n.Length > 0 && t.Path.Replace('\\', '/').EndsWith("/" + n.TrimStart('/'), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Who may approve <paramref name="request"/>: the approvers of the first ask rule covering it; empty means anyone.</summary>
    public IReadOnlyList<string> ApproversFor(BotApprovalRequest? request)
    {
        if (request is null || BotPolicy.FirstAsk(this, request) is not { } rule) return [];
        if (OrgPolicy.Current() is { } policy && policy.Ask.Contains(rule) && policy.Approvers.TryGetValue(rule, out var org)) return org;
        return Approvers.TryGetValue(rule, out var who) ? who : [];
    }

    /// <summary>
    /// The budget as the file wrote it, before the organization policy's ceilings made <see cref="Budget"/>: what a person
    /// enabled, so a policy that lowers a ceiling doesn't turn the bot off.
    /// </summary>
    public BotBudget? DeclaredBudget { get; init; }

    /// <summary>
    /// What a person agrees to when they enable the bot: its model, tools, approvals, triggers, workspace, budget, and the
    /// team files it may run, content included (a team file starts MCP servers and picks models). A change to any of them (an edit, a pull, the bot rewriting its own file) turns the bot off until it is enabled
    /// again. Its description, goal and instructions aren't part of it: they can't give it anything its approvals don't.
    /// </summary>
    public string Fingerprint()
    {
        static string Sorted(IEnumerable<string>? xs) =>
            xs is null ? "(none)" : string.Join("\u0001", xs.Select(x => x.Trim()).OrderBy(x => x, StringComparer.Ordinal));
        var text = string.Join("\u0002",
            Model ?? "",
            Tools is null ? "(read-only)" : Sorted(Tools),
            Sorted(Allow),
            (Deny.Count == 0 && Ask.Count == 0 ? "" : $"deny:{Sorted(Deny)}|ask:{Sorted(Ask)}") +
                (Approvers.Count == 0 ? "" : "|approvers:" + Sorted(Approvers.Select(kv => $"{kv.Key.Trim()}={Sorted(kv.Value)}"))),
            Sorted(Triggers.Select(t => $"{t.Key}|{t.Message}")),
            Workspace.ToString(),
            Declared(DeclaredBudget ?? Budget, Teams.Count));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    // Unchanged from before maxParallel for a bot without it, so upgrading fuseraft leaves enabled bots enabled.
    private string Declared(BotBudget b, int teams) =>
        $"{b.MaxWakesPerDay}/{b.MaxAudits}/{b.MaxMinutes}/{b.MaxTokens}/{b.MaxTokensPerDay}" +
        (b.MaxParallel == 1 ? "" : $"|parallel:{b.MaxParallel}") +
        (teams == 0 ? "" : $"|teams:{string.Join("\u0001", Teams.Select(t => $"{t.Path}={t.Digest ?? "(unreadable)"}".Trim()).OrderBy(x => x, StringComparer.Ordinal))}|teamMinutes:{b.MaxTeamMinutes}");
}

public sealed record BotLoadResult(IReadOnlyList<BotDefinition> Bots, IReadOnlyList<string> Problems);

/// <summary>
/// Reads bot files. Strict where a subagent file is lenient: a bot runs with nobody watching, so a
/// misspelled <c>budget</c> or a malformed trigger is an error, never a silently ignored field.
/// </summary>
public static class BotDefinitionLoader
{
    private const long MaxFileBytes = 64 * 1024;

    private static readonly Regex NamePattern = new(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);

    private static readonly HashSet<string> KnownFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "name", "description", "model", "tools", "goal", "triggers", "approvals", "budget", "workspace",
        "timezone", "teams", "escalate",
    };

    private static readonly HashSet<string> TriggerFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "cron", "event", "message", "branch", "label", "command", "forge", "queue",
    };

    private static readonly string[] BudgetFields = ["maxWakesPerDay", "maxAudits", "maxMinutes", "maxTokens", "maxTokensPerDay", "maxTeamMinutes", "maxItemMinutes", "maxParallel"];

    /// <summary>Where a project's bot files live: committed, shared with everyone who clones it.</summary>
    public static string Directory(string projectRoot) => Path.Combine(projectRoot, ".fuseraft", "bots");

    /// <summary>
    /// Where your personal bots for a project live: in your fuseraft home, never committed, run only where they're
    /// defined. Next to the project's bot state, under a name no bot can have.
    /// </summary>
    public static string PersonalDirectory(string projectRoot) =>
        Path.Combine(FuseraftPaths.GlobalRoot, "bots", FuseraftPaths.ProjectSlug(Path.GetFullPath(projectRoot)), ".personal");

    public static BotLoadResult LoadAll(string projectRoot)
    {
        var bots     = new List<BotDefinition>();
        var problems = new List<string>();
        Load(Directory(projectRoot), personal: false);
        Load(PersonalDirectory(projectRoot), personal: true);
        return new BotLoadResult(bots, problems);

        void Load(string dir, bool personal)
        {
            if (!System.IO.Directory.Exists(dir)) return;
            foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.md", SearchOption.TopDirectoryOnly)
                         .Where(f => !Path.GetFileName(f).Equals("README.md", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var fileProblems = new List<string>();
                if (TryLoad(file, out var bot, fileProblems, projectRoot) && bot is not null)
                {
                    if (bots.FirstOrDefault(b => b.Name == bot.Name) is { } other)
                        problems.Add(personal && !other.Personal
                            ? $"{file}: the project already has a bot named '{bot.Name}' ({other.SourcePath}); rename this personal one"
                            : $"{file}: another bot file is already named '{bot.Name}'");
                    else
                        bots.Add(bot with { Personal = personal });
                }
                problems.AddRange(fileProblems);
            }
        }
    }

    /// <summary>Finds one bot by name, or explains why it can't be used.</summary>
    public static BotDefinition Find(string projectRoot, string name)
    {
        var load = LoadAll(projectRoot);
        var bot  = load.Bots.FirstOrDefault(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (bot is not null) return bot;

        // A problem is "<path>: <what>"; the separator is ": ", since a Windows path has a colon of its own (C:\).
        var mine = load.Problems.Where(p => p.IndexOf(": ", StringComparison.Ordinal) is var at and > 0
            && Path.GetFileNameWithoutExtension(p[..at]).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count > 0) throw new InvalidOperationException(string.Join("\n", mine));
        var known = load.Bots.Count == 0 ? "none" : string.Join(", ", load.Bots.Select(b => b.Name));
        throw new InvalidOperationException($"No bot named '{name}' in {Directory(projectRoot)} (bots: {known}).");
    }

    public static bool TryLoad(string path, out BotDefinition? bot, List<string> problems, string? projectRoot = null)
    {
        bot = null;
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                problems.Add($"{path}: larger than {MaxFileBytes / 1024} KB");
                return false;
            }
            return TryParse(path, File.ReadAllText(path), out bot, problems, projectRoot);
        }
        catch (IOException ex)
        {
            problems.Add($"{path}: could not be read ({ex.Message})");
            return false;
        }
    }

    /// <summary>
    /// Parses one bot file. Every problem is an error: on any, returns false. <paramref name="projectRoot"/> is where
    /// <c>teams:</c> paths are read from; without it, a project bot's root is found from its path.
    /// </summary>
    public static bool TryParse(string path, string content, out BotDefinition? bot, List<string> problems, string? projectRoot = null)
    {
        bot = null;
        var errors = new List<string>();
        void Error(string message) => errors.Add($"{path}: {message}");

        if (!SubagentDefinitionLoader.TrySplitFrontmatter(content, out var yaml, out var body))
        {
            problems.Add($"{path}: no YAML frontmatter (the file must start with a '---' block)");
            return false;
        }

        Dictionary<string, object?> fm;
        try
        {
            var raw = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object?>>(yaml) ?? [];
            fm = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in raw)
            {
                if (!fm.TryAdd(key, value))
                {
                    problems.Add($"{path}: '{key}' is written twice");
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            problems.Add($"{path}: invalid frontmatter YAML ({ex.Message.Split('\n')[0].Trim()})");
            return false;
        }

        foreach (var key in fm.Keys.Where(k => !KnownFields.Contains(k)).OrderBy(k => k, StringComparer.Ordinal))
            Error($"unknown field '{key}' (bot fields: {string.Join(", ", KnownFields.Order(StringComparer.Ordinal))})");

        var name = (Scalar(fm, "name") ?? Path.GetFileNameWithoutExtension(path)).Trim();
        if (!NamePattern.IsMatch(name))
            Error($"name '{name}' must be lowercase letters, digits, '-' or '_' (max 64 chars)");

        var description = Scalar(fm, "description")?.Trim() ?? string.Empty;
        if (description.Length == 0) Error("'description' is required: one line saying what the bot is for");

        var goal = Scalar(fm, "goal")?.Trim() ?? string.Empty;
        if (goal.Length == 0) Error("'goal' is required: the ongoing outcome the bot works toward");

        if (string.IsNullOrWhiteSpace(body)) Error("the Markdown body is empty; it is the bot's instructions");

        var timeZone = TimeZoneInfo.Local;
        if (Scalar(fm, "timezone") is { } tzName)
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(tzName.Trim(), out var found))
                Error($"timezone '{tzName}' is not a known time zone (use an IANA name such as Europe/Berlin, or UTC)");
            else
                timeZone = found;
        }

        var triggers  = ParseTriggers(fm, Error);
        var (allow, deny, ask, approvers) = ParseApprovals(fm, Error);
        var budget    = ParseBudget(fm, Error);
        var teams     = ParseTeams(fm, projectRoot ?? RootOf(path), Error);
        if (teams.Count == 0 && budget.MaxTeamMinutes != BotBudget.DefaultTeamMinutes)
            Error("budget.maxTeamMinutes applies only to a bot with teams");
        var escalate = Scalar(fm, "escalate")?.Trim() is { Length: > 0 } esc ? esc : null;
        if (escalate is not null && !ApproverPattern.IsMatch(escalate))
            Error($"escalate '{escalate}' must be a user name or crew role (owner, operator)");
        var workspace = BotWorkspace.Shared;
        if (Scalar(fm, "workspace") is { } ws)
        {
            if (ws.Equals("shared", StringComparison.OrdinalIgnoreCase)) workspace = BotWorkspace.Shared;
            else if (ws.Equals("worktree", StringComparison.OrdinalIgnoreCase)) workspace = BotWorkspace.Worktree;
            else Error($"workspace '{ws}' must be 'shared' or 'worktree'");
        }

        if (budget.MaxParallel > 1 && workspace != BotWorkspace.Worktree)
            Error("budget.maxParallel needs 'workspace: worktree': each parallel wake works in a worktree of its own");
        if (budget.MaxParallel > 1 && triggers.All(t => t.Event != BotEvents.Work))
            Error($"budget.maxParallel applies to a bot with a '{BotEvents.Work}' trigger: it runs one wake per work item");

        if (errors.Count > 0)
        {
            problems.AddRange(errors);
            return false;
        }

        bot = new BotDefinition(
            name, description, goal, body.Trim(),
            Model:      Scalar(fm, "model")?.Trim() is { Length: > 0 } m ? m : null,
            Tools:      ParseList(fm, "tools", nullWhenMissing: true),
            Triggers:   triggers,
            Allow:      allow,
            Budget:     budget,
            Workspace:  workspace,
            TimeZone:   timeZone,
            SourcePath: path) { Deny = deny, Ask = ask, Approvers = approvers, Teams = teams, Escalate = escalate, DeclaredBudget = budget };
        if (OrgPolicyCeiling() is { } ceiling) bot = bot with { Budget = ceiling.Cap(budget) };
        return true;
    }

    // A policy that doesn't load is reported where it's enforced (enabling, waking, approvals), not as a broken bot file.
    private static OrgBudget? OrgPolicyCeiling()
    {
        try { return OrgPolicy.Current()?.Budget; }
        catch (InvalidOperationException) { return null; }
    }

    private static List<BotTrigger> ParseTriggers(Dictionary<string, object?> fm, Action<string> error)
    {
        var result = new List<BotTrigger>();
        if (!fm.TryGetValue("triggers", out var raw) || raw is null) return result;
        if (raw is not IEnumerable<object> items || raw is string)
        {
            error("'triggers' must be a list, e.g. '- cron: \"0 9 * * 1-5\"' or '- event: ciFailed'");
            return result;
        }

        var index = 0;
        foreach (var item in items)
        {
            index++;
            if (item is not IDictionary<object, object?> map)
            {
                error($"trigger {index} must be a mapping with 'cron' or 'event'");
                continue;
            }
            var t = map.ToDictionary(kv => kv.Key.ToString() ?? string.Empty, kv => kv.Value?.ToString(), StringComparer.OrdinalIgnoreCase);
            foreach (var key in t.Keys.Where(k => !TriggerFields.Contains(k)))
                error($"trigger {index}: unknown field '{key}' ({string.Join(", ", TriggerFields)})");

            t.TryGetValue("cron", out var cron);
            t.TryGetValue("event", out var evt);
            t.TryGetValue("message", out var message);
            t.TryGetValue("branch", out var branch);
            t.TryGetValue("label", out var label);
            t.TryGetValue("command", out var command);
            t.TryGetValue("forge", out var forge);
            t.TryGetValue("queue", out var queue);
            cron = cron?.Trim(); evt = evt?.Trim();
            command = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
            forge   = string.IsNullOrWhiteSpace(forge) ? null : forge.Trim().ToLowerInvariant();
            queue   = string.IsNullOrWhiteSpace(queue) ? null : queue.Trim();

            if ((cron is null) == (evt is null))
            {
                error($"trigger {index} needs exactly one of 'cron' and 'event'");
                continue;
            }
            if (cron is not null)
            {
                try { CronExpression.Parse(cron); }
                catch (CronFormatException ex)
                {
                    error($"trigger {index}: cron '{cron}' is not a 5-field cron expression ({ex.Message})");
                    continue;
                }
                if (branch is not null || label is not null || command is not null || forge is not null || queue is not null)
                    error($"trigger {index}: 'branch', 'label', 'command', 'forge' and 'queue' apply only to events");
            }
            else
            {
                var known = BotEvents.Known.FirstOrDefault(k => k.Equals(evt, StringComparison.OrdinalIgnoreCase));
                if (known is null)
                {
                    error($"trigger {index}: unknown event '{evt}' (events: {string.Join(", ", BotEvents.Known)})");
                    continue;
                }
                evt = known;
                if (branch is not null && evt != BotEvents.CiFailed)
                    error($"trigger {index}: 'branch' applies only to {BotEvents.CiFailed}");
                if (label is not null && evt != BotEvents.IssueOpened)
                    error($"trigger {index}: 'label' applies only to {BotEvents.IssueOpened}");
                if (evt == BotEvents.Poll && command is null)
                    error($"trigger {index}: {BotEvents.Poll} needs 'command': one that prints a JSON array of items, each with an id and a title");
                if (command is not null && evt != BotEvents.Poll)
                    error($"trigger {index}: 'command' applies only to {BotEvents.Poll}");
                if (forge is not null && evt is not (BotEvents.CiFailed or BotEvents.IssueOpened))
                    error($"trigger {index}: 'forge' applies only to {BotEvents.CiFailed} and {BotEvents.IssueOpened}");
                else if (forge is not null && !BotForges.Known.Contains(forge))
                    error($"trigger {index}: forge '{forge}' must be one of {string.Join(", ", BotForges.Known)} (a poll trigger reads anything else)");
                if (queue is not null && evt is not (BotEvents.Poll or BotEvents.CiFailed or BotEvents.IssueOpened))
                    error($"trigger {index}: 'queue' applies only to {BotEvents.Poll}, {BotEvents.CiFailed} and {BotEvents.IssueOpened}");
                else if (queue is not null && !NamePattern.IsMatch(queue))
                    error($"trigger {index}: queue '{queue}' must name a bot of the crew");
            }
            result.Add(new BotTrigger(cron, evt, string.IsNullOrWhiteSpace(message) ? null : message.Trim(),
                string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(), string.IsNullOrWhiteSpace(label) ? null : label.Trim())
            {
                Command = command, Forge = forge is BotForges.GitHub ? null : forge, Queue = queue,
            });
        }

        foreach (var dup in result.GroupBy(r => r.Key).Where(g => g.Count() > 1))
            error($"the same trigger is listed twice ({dup.First().Describe()})");
        return result;
    }

    private static readonly Regex ApproverPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._@-]{0,99}$", RegexOptions.Compiled);

    private static (List<string> Allow, List<string> Deny, List<string> Ask, Dictionary<string, IReadOnlyList<string>> Approvers) ParseApprovals(
        Dictionary<string, object?> fm, Action<string> error)
    {
        if (!fm.TryGetValue("approvals", out var raw) || raw is null) return ([], [], [], []);
        if (raw is not IDictionary<object, object?> map)
        {
            error("'approvals' must be a mapping, e.g. 'approvals: { allow: [write_file, \"shell: dotnet test\"] }'");
            return ([], [], [], []);
        }
        string[] fields = ["allow", "ask", "deny", "approvers"];
        foreach (var key in map.Keys.Select(k => k.ToString()).Where(k => !fields.Contains(k, StringComparer.OrdinalIgnoreCase)))
            error($"approvals: unknown field '{key}' (allow, ask, deny, approvers; anything not allowed goes to the inbox while nobody is watching)");

        List<string> Rules(string field, bool paths)
        {
            var rules = ToList(map.FirstOrDefault(kv => field.Equals(kv.Key.ToString(), StringComparison.OrdinalIgnoreCase)).Value);
            foreach (var rule in rules)
                if (BotApprovalRule.Parse(rule, paths) is null)
                    error($"approvals.{field}: '{rule}' is not a rule (a tool name such as write_file, 'shell', 'shell: <command prefix>'" +
                          (paths ? ", or 'path: <glob>')" : ")"));
            return rules;
        }
        var ask = Rules("ask", paths: true);
        return (Rules("allow", paths: false), Rules("deny", paths: true), ask, ParseApprovers(map, ask, error));
    }

    private static Dictionary<string, IReadOnlyList<string>> ParseApprovers(IDictionary<object, object?> approvals, List<string> ask, Action<string> error)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var raw = approvals.FirstOrDefault(kv => "approvers".Equals(kv.Key.ToString(), StringComparison.OrdinalIgnoreCase)).Value;
        if (raw is null) return result;
        if (raw is not IDictionary<object, object?> map)
        {
            error("approvals.approvers must map an ask rule to who may approve it, e.g. 'approvers: { \"shell: gh release\": [owner, sam] }'");
            return result;
        }
        foreach (var (key, value) in map)
        {
            var rule = key.ToString()?.Trim() ?? "";
            var asked = ask.FirstOrDefault(a => a.Trim() == rule);
            if (asked is null)
            {
                error($"approvals.approvers: '{rule}' isn't one of the ask rules; only an ask rule has approvers");
                continue;
            }
            var who = ToList(value);
            if (who.Count == 0) error($"approvals.approvers: '{rule}' names nobody");
            foreach (var name in who.Where(n => !ApproverPattern.IsMatch(n)))
                error($"approvals.approvers: '{name}' isn't a user name or role");
            result[asked] = who;
        }
        return result;
    }

    private static BotBudget ParseBudget(Dictionary<string, object?> fm, Action<string> error)
    {
        var d = BotBudget.Default;
        if (!fm.TryGetValue("budget", out var raw) || raw is null) return d;
        if (raw is not IDictionary<object, object?> map)
        {
            error("'budget' must be a mapping, e.g. 'budget: { maxWakesPerDay: 12 }'");
            return d;
        }

        long Read(string key, long fallback, long min, long max)
        {
            var entry = map.FirstOrDefault(kv => key.Equals(kv.Key.ToString(), StringComparison.OrdinalIgnoreCase));
            if (entry.Key is null) return fallback;
            if (long.TryParse(entry.Value?.ToString()?.Replace("_", ""), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max)
                return n;
            error($"budget.{key} '{entry.Value}' must be a whole number from {min:N0} to {max:N0}");
            return fallback;
        }

        foreach (var key in map.Keys.Select(k => k.ToString())
                     .Where(k => k is not null && !BudgetFields.Contains(k, StringComparer.OrdinalIgnoreCase)))
            error($"budget: unknown field '{key}' ({string.Join(", ", BudgetFields)})");

        var perWake = Read("maxTokens", d.MaxTokens, 10_000, 1_000_000_000);
        var perDay  = Read("maxTokensPerDay", Math.Max(d.MaxTokensPerDay, perWake), 10_000, 10_000_000_000);
        if (perDay < perWake) error($"budget.maxTokensPerDay ({perDay:N0}) is less than budget.maxTokens ({perWake:N0})");
        return new BotBudget(
            (int)Read("maxWakesPerDay", d.MaxWakesPerDay, 1, 1440),
            (int)Read("maxAudits",      d.MaxAudits,      1, 50),
            (int)Read("maxMinutes",     d.MaxMinutes,     1, 24 * 60),
            perWake, perDay)
        {
            MaxTeamMinutes = (int)Read("maxTeamMinutes", BotBudget.DefaultTeamMinutes, 1, 24 * 60),
            MaxItemMinutes = (int)Read("maxItemMinutes", BotBudget.DefaultItemMinutes, 5, 7 * 24 * 60),
            MaxParallel    = (int)Read("maxParallel", 1, 1, 8),
        };
    }

    // <root>/.fuseraft/bots/<bot>.md: a project bot. A personal bot's root isn't in its path.
    private static string? RootOf(string botPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(botPath));
        if (dir is null || !Path.GetFileName(dir).Equals("bots", StringComparison.Ordinal)) return null;
        var dotFuseraft = Path.GetDirectoryName(dir);
        return dotFuseraft is not null && Path.GetFileName(dotFuseraft).Equals(".fuseraft", StringComparison.Ordinal)
            ? Path.GetDirectoryName(dotFuseraft) : null;
    }

    private static List<BotTeam> ParseTeams(Dictionary<string, object?> fm, string? projectRoot, Action<string> error)
    {
        var result = new List<BotTeam>();
        if (!fm.TryGetValue("teams", out var raw) || raw is null) return result;
        if (raw is not IEnumerable<object> || raw is string)
        {
            error("'teams' must be a list of team files, e.g. 'teams: [.fuseraft/config/swe.yaml]'");
            return result;
        }
        foreach (var entry in ToList(raw))
        {
            if (Path.GetExtension(entry).ToLowerInvariant() is not (".yaml" or ".yml" or ".json"))
            {
                error($"teams: '{entry}' must be a team file (.yaml, .yml or .json)");
                continue;
            }
            var name = Path.GetFileNameWithoutExtension(entry);
            if (result.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                error($"teams: two team files are named '{name}'; a bot names a team by its file name");
                continue;
            }
            if (projectRoot is null)
            {
                result.Add(new BotTeam(name, entry, null));
                continue;
            }
            var full = Path.GetFullPath(Path.Combine(projectRoot, FuseraftPaths.ExpandTilde(entry)));
            if (!File.Exists(full))
            {
                error($"teams: '{entry}' doesn't exist (paths are read from {projectRoot})");
                continue;
            }
            result.Add(new BotTeam(name, full, TeamDigest(full)));
        }
        return result;
    }

    /// <summary>
    /// A hash of a team file and the markdown agent files it names (<c>Reviewer: agents/reviewer.md</c>), so a change to
    /// any of them turns the bot off. Null when the team file can't be read.
    /// </summary>
    internal static string? TeamDigest(string teamPath)
    {
        try
        {
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var text = File.ReadAllText(teamPath);
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(text));
            var dir = Path.GetDirectoryName(teamPath)!;
            foreach (var file in AgentFiles(text).Order(StringComparer.Ordinal))
            {
                var full = Path.GetFullPath(Path.Combine(dir, file));
                sha.AppendData(System.Text.Encoding.UTF8.GetBytes($"\u0000{file}\u0000"));
                if (File.Exists(full)) sha.AppendData(File.ReadAllBytes(full));
            }
            return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static IEnumerable<string> AgentFiles(string teamText)
    {
        object? root;
        try { root = new DeserializerBuilder().Build().Deserialize<object?>(teamText); }
        catch (Exception) { yield break; }
        // agents: sits at the top level beside team: <name>; a nested team: map holds it too.
        if ((Get(root, "agents") ?? Get(Get(root, "team"), "agents")) is not IDictionary<object, object?> agents) yield break;
        foreach (var value in agents.Values)
            if (value is string s && s.Trim().EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                yield return s.Trim();

        static object? Get(object? map, string key) => map is IDictionary<object, object?> d
            ? d.FirstOrDefault(kv => key.Equals(kv.Key?.ToString(), StringComparison.OrdinalIgnoreCase)).Value
            : null;
    }

    private static List<string>? ParseList(Dictionary<string, object?> fm, string key, bool nullWhenMissing)
    {
        if (!fm.TryGetValue(key, out var raw)) return nullWhenMissing ? null : [];
        return ToList(raw);
    }

    private static List<string> ToList(object? raw)
    {
        IEnumerable<string> items = raw switch
        {
            null                   => [],
            string s               => s.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            IEnumerable<object> xs => xs.Select(x => x?.ToString() ?? string.Empty),
            _                      => [raw.ToString() ?? string.Empty],
        };
        return [.. items.Select(i => i.Trim()).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static string? Scalar(Dictionary<string, object?> fm, string key) =>
        fm.TryGetValue(key, out var v) && v is not IEnumerable<object> and not IDictionary<object, object?> ? v?.ToString() : null;
}
