using Microsoft.Extensions.FileSystemGlobbing;
using fuseraft.Infrastructure.Plugins;

namespace fuseraft.Core.Bots;

/// <summary>What a bot's approvals say about one call.</summary>
public enum BotVerdict
{
    /// <summary>A rule, a grant or a once-grant allows it.</summary>
    Allow,
    /// <summary>A person decides: it goes to the inbox.</summary>
    Inbox,
    /// <summary>A deny rule or a built-in rule refuses it. Nobody is asked, and no answer allows it.</summary>
    Refuse,
}

/// <summary>The verdict, and the rule behind it, for the run log and the bot.</summary>
public sealed record BotJudgement(BotVerdict Verdict, string? Rule = null)
{
    public static readonly BotJudgement Ask = new(BotVerdict.Inbox);
}

/// <summary>
/// A bot's approvals, applied in a fixed order: the built-in rules and <c>deny</c> refuse; <c>ask</c> sends the call to a
/// person even when an allow rule or grant matches, and only that person's once-approval lets it through; then
/// <c>allow</c>, the grants approved "always" and the once-approvals. Anything else goes to the inbox.
/// </summary>
public static class BotPolicy
{
    /// <summary>
    /// Judges <paramref name="request"/>. With <paramref name="consumeOnce"/> a matching once-approval is used up, as a
    /// wake does; a chat only asks whether the call is refused.
    /// </summary>
    public static BotJudgement Judge(BotDefinition bot, BotState state, BotApprovalRequest request, bool consumeOnce = true)
    {
        if (Refusal(bot, request) is { } refused) return refused;

        var policy = OrgPolicy.Current();
        var asks = FirstAsk(bot, request);
        var anyShell = policy?.AllowAnyShell ?? true;
        if (asks is null && FirstAllowing(bot.Allow, request, anyShell) is { } allowed) return new BotJudgement(BotVerdict.Allow, $"allow: {allowed}");
        if (asks is null && FirstAllowing(state.Grants, request, anyShell) is { } granted) return new BotJudgement(BotVerdict.Allow, $"approved always: {granted}");

        var once = state.OnceGrants.FindIndex(g => g == request);
        if (once >= 0)
        {
            if (consumeOnce) state.OnceGrants.RemoveAt(once);
            return new BotJudgement(BotVerdict.Allow, "approved once");
        }
        return asks is null ? BotJudgement.Ask : new BotJudgement(BotVerdict.Inbox, $"ask: {asks}");
    }

    /// <summary>The built-in or deny rule that refuses the call, or null. Holds in chats too, with a person there.</summary>
    public static BotJudgement? Refusal(BotDefinition bot, BotApprovalRequest request)
    {
        if (BuiltIn(request) is { } why) return new BotJudgement(BotVerdict.Refuse, why);
        OrgPolicy? policy;
        try { policy = OrgPolicy.Current(); }
        catch (InvalidOperationException ex) { return new BotJudgement(BotVerdict.Refuse, ex.Message); }
        if (policy is not null && FirstCovering(policy.Deny, request) is { } org) return new BotJudgement(BotVerdict.Refuse, $"organization policy deny: {org}");
        return FirstCovering(bot.Deny, request) is { } rule ? new BotJudgement(BotVerdict.Refuse, $"deny: {rule}") : null;
    }

    /// <summary>Whether an <c>ask</c> rule covers the call: such a call can only ever be approved once.</summary>
    public static bool Asks(BotDefinition bot, BotApprovalRequest request) => FirstAsk(bot, request) is not null;

    /// <summary>
    /// The first ask rule that covers the call, the organization policy's before the bot's own, as written; it decides
    /// who approves, so a bot can't hand a class of change the policy gave to named approvers to anyone.
    /// </summary>
    public static string? FirstAsk(BotDefinition bot, BotApprovalRequest request) =>
        (OrgPolicy.Current() is { } policy ? FirstCovering(policy.Ask, request) : null) ?? FirstCovering(bot.Ask, request);

    private static string? FirstAllowing(IEnumerable<string> rules, BotApprovalRequest request, bool anyShell = true) =>
        rules.FirstOrDefault(r => BotApprovalRule.Parse(r) is { } rule && (anyShell || !rule.AnyShell) && rule.Allows(request));

    private static string? FirstCovering(IEnumerable<string> rules, BotApprovalRequest request) =>
        rules.FirstOrDefault(r => BotApprovalRule.Parse(r, paths: true) is { } rule && Covers(rule, request));

    /// <summary>
    /// Whether a deny or ask rule covers the call. Stricter than allowing: a shell rule covers a command when any command
    /// in it (each part of a chain or pipe, and what <c>$(…)</c> runs) starts with the prefix, and when the command can
    /// run code that can't be read (<c>bash -c "…"</c>, <c>eval</c>), when it names the prefix anywhere.
    /// </summary>
    internal static bool Covers(BotApprovalRule rule, BotApprovalRequest request)
    {
        if (rule.PathGlob is { } glob)
            return request.Kind != "shell_command" && PathMatches(glob, request.Subject);
        if (request.Kind != "shell_command") return rule.Allows(request);
        if (rule.AnyShell) return true;
        if (rule.ShellPrefix is not { } prefix) return false;

        var prefixWords = Words(prefix);
        var commands = DangerousCommandDetector.EnumerateCommands(request.Subject);
        if (commands is not null && commands.Any(c => StartsWith(Words(c.Text), prefixWords, basename: true)))
            return true;
        var opaque = commands is null || commands.Any(c => BotApprovalRule.IsInterpreter(c.Name));
        return opaque && NamesPrefix(request.Subject, prefix);
    }

    // The built-in rules every bot has, which nothing turns off. The shell tool already refuses the catastrophic commands
    // (wiping the disk, writing a device, piping a download into a shell, sudo); these are the ones that are ordinary
    // for a person and never for a bot nobody is watching.
    private static string? BuiltIn(BotApprovalRequest request)
    {
        var text = request.Kind == "shell_command" ? request.Subject : $"{request.Action} {request.Subject}";
        if (MetadataHosts.Any(h => text.Contains(h, StringComparison.OrdinalIgnoreCase)))
            return "built-in: the cloud metadata endpoint, which hands out the machine's credentials";
        if (request.Kind != "shell_command") return null;

        var commands = DangerousCommandDetector.EnumerateCommands(request.Subject);
        if (commands is null)
            return NamesPrefix(request.Subject, "git push") && RewritesHistory(Words(request.Subject))
                ? "built-in: a force, delete or mirror push to a branch that isn't the bot's own (bots/…)" : null;
        foreach (var c in commands)
        {
            if (c.Name != "git") continue;
            var args = c.Args.ToList();
            if (GitSubcommand(args) is not { } sub || args[sub] != "push") continue;
            if (ForcesOutsideBotBranches(args.Skip(sub + 1).ToList()))
                return "built-in: a force, delete or mirror push to a branch that isn't the bot's own (bots/…)";
        }
        return null;
    }

    // git's options that take a value before the subcommand: git -C dir push, git -c k=v push.
    private static readonly HashSet<string> GitValueOptions = ["-C", "-c", "--git-dir", "--work-tree", "--namespace", "--exec-path", "--config-env"];

    private static int? GitSubcommand(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (GitValueOptions.Contains(args[i])) { i++; continue; }
            if (!args[i].StartsWith('-')) return i;
        }
        return null;
    }

    private static readonly string[] MetadataHosts = ["169.254.169.254", "metadata.google.internal", "fd00:ec2::254", "100.100.100.200"];

    private static bool RewritesHistory(IReadOnlyList<string> words) =>
        words.Any(w => w is "-f" or "--force" or "--mirror" or "--delete" or "-d" || w.StartsWith("--force-with-lease", StringComparison.Ordinal)
                       || w.StartsWith("--force-if-includes", StringComparison.Ordinal));

    // A push's arguments after "push": destructive when forced, mirrored or deleting, unless every branch it names is
    // the bot's own (bots/<name>). With no branch named, the push goes to wherever the branch tracks: refused.
    private static bool ForcesOutsideBotBranches(IReadOnlyList<string> args)
    {
        var flags   = args.Where(a => a.StartsWith('-')).ToList();
        var targets = args.Where(a => !a.StartsWith('-')).Skip(1).ToList(); // the first is the remote
        var forced  = RewritesHistory(flags) || targets.Any(t => t.StartsWith('+') || t.StartsWith(':'));
        if (!forced) return false;
        if (flags.Contains("--mirror") || flags.Contains("--all") || targets.Count == 0) return true;
        return targets.Any(t =>
        {
            var dest = t.TrimStart('+');
            dest = dest.Contains(':') ? dest[(dest.IndexOf(':') + 1)..] : dest;
            dest = dest.StartsWith("refs/heads/", StringComparison.Ordinal) ? dest["refs/heads/".Length..] : dest;
            return !dest.StartsWith("bots/", StringComparison.Ordinal);
        });
    }

    private static bool PathMatches(string glob, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Replace('\\', '/');
        var matcher = new Matcher(OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        matcher.AddInclude(glob.Replace('\\', '/').TrimStart('/'));
        // The path may be absolute or relative to the project or a worktree: try it from each of its directories down.
        var parts = p.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
            if (matcher.Match(string.Join('/', parts.Skip(i))).HasMatches) return true;
        return false;
    }

    private static string[] Words(string text) =>
        DangerousCommandDetector.Normalize(text).Split((char[])[' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

    private static bool StartsWith(string[] words, string[] prefix, bool basename)
    {
        if (words.Length < prefix.Length || prefix.Length == 0) return false;
        for (var i = 0; i < prefix.Length; i++)
        {
            var w = i == 0 && basename ? Path.GetFileName(words[0].Trim('"', '\'')) : words[i].Trim('"', '\'');
            if (!string.Equals(w, prefix[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool NamesPrefix(string text, string prefix) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            string.Join(' ', Words(text)),
            $@"(?<![A-Za-z0-9_.\-]){string.Join(@"\s+", Words(prefix).Select(System.Text.RegularExpressions.Regex.Escape))}(?![A-Za-z0-9_\-])");
}
