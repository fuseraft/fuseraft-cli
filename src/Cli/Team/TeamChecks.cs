using System.Text.Json;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Team;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Team;

/// <summary>
/// A compiled gate: the predicates the engine runs, the sentence the agent is told, and, for a gate that
/// parses what the agent writes, the exact format it needs.
/// </summary>
internal sealed record CompiledCheck(List<ContractPredicate> Predicates, string Description, string? Guidance = null);

/// <summary>The built-in checks a <c>Requires:</c> list accepts, and how each compiles to engine predicates.</summary>
internal static class TeamChecks
{
    private static readonly Dictionary<string, string[]> Options = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fileExists"]               = [],
        ["filesWritten"]             = [],
        ["checklistComplete"]        = [],
        ["commandSucceeded"]         = ["fallback", "dependsOn"],
        ["testReport"]               = ["noFailures", "hasAssertions", "dependsOn"],
        ["relatedTestsPass"]         = [],
        ["anyFileWritten"]           = ["fallback"],
        ["reviewJudgement"]          = [],
        ["acceptanceCriteriaPassed"] = [],
        ["sessionContextWritten"]    = [],
        ["noRepeatedShellFailures"]  = [],
    };

    // Format version 1 reserves these, so an artifact can't take one. A check added later never invalidates a file:
    // an artifact that already has its name keeps it, and a bare name in requires: still means the artifact.
    private static readonly HashSet<string> ReservedV1 = new(StringComparer.OrdinalIgnoreCase)
    {
        "fileExists", "filesWritten", "checklistComplete", "commandSucceeded", "testReport", "relatedTestsPass",
        "anyFileWritten", "reviewJudgement", "acceptanceCriteriaPassed", "sessionContextWritten", "noRepeatedShellFailures",
    };

    /// <summary>True when an artifact can't be called <paramref name="name"/>: it is a check name team format 1 reserves.</summary>
    public static bool IsReserved(string name) => ReservedV1.Contains(name);

    /// <summary>The options <paramref name="check"/> takes.</summary>
    public static IReadOnlyList<string> OptionsOf(string check) => Options[check];

    /// <summary>Names of every built-in check, for error messages and docs.</summary>
    public static IEnumerable<string> Names => Options.Keys;

    /// <summary>True when <paramref name="name"/> is a built-in check.</summary>
    public static bool IsCheck(string name) => Options.ContainsKey(name);

    /// <summary>Compiles one <c>Requires:</c> item. <paramref name="at"/> locates it for error messages.</summary>
    public static CompiledCheck Compile(JsonElement item, TeamConfig team, string at, TeamCompileState state)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var name = item.GetString()!;
            if (team.Artifacts.TryGetValue(name, out var artifact))
                return ArtifactCheck(name, artifact);
            if (IsCheck(name))
                return Build(Canonical(name), arg: null, item, team, at, state);
            throw Unknown(name, team, at);
        }

        if (item.ValueKind != JsonValueKind.Object)
            throw new TeamConfigException($"{at}: each requires item is an artifact name, a check name, or a map like 'filesWritten: brief.files_to_change'.");

        var checks = item.EnumerateObject().Where(p => IsCheck(p.Name)).ToList();
        if (checks.Count != 1)
        {
            var first = item.EnumerateObject().Select(p => p.Name).FirstOrDefault() ?? "?";
            if (checks.Count == 0) throw Unknown(first, team, at);
            throw new TeamConfigException($"{at}: one check per item; split {string.Join(" and ", checks.Select(c => c.Name))} into separate items.");
        }

        var check = Canonical(checks[0].Name);
        foreach (var p in item.EnumerateObject().Where(p => !IsCheck(p.Name)))
            if (!Options[check].Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                throw new TeamConfigException(
                    $"{at}: '{p.Name}' isn't an option of {check}." +
                    (Options[check].Length > 0 ? $" Options: {string.Join(", ", Options[check])}." : " It takes no options."));

        return Build(check, checks[0].Value, item, team, at, state);
    }

    private static CompiledCheck ArtifactCheck(string name, ArtifactConfig artifact)
    {
        var predicates = new List<ContractPredicate> { new() { Type = "FileExists", Path = artifact.Path } };
        if (artifact.Shape is { } shape)
            predicates.Add(new() { Type = "Shape", Path = artifact.Path, Shape = shape.GetRawText() });
        return new(predicates, artifact.Shape is null
            ? $"`{name}` exists at {artifact.Path}"
            : $"`{name}` exists at {artifact.Path} and matches its shape");
    }

    private static CompiledCheck Build(string check, JsonElement? arg, JsonElement item, TeamConfig team, string at, TeamCompileState state)
    {
        string? Text() => arg is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        string? Opt(string key)
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in item.EnumerateObject())
                if (p.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
                    return p.Value.ValueKind switch
                    {
                        JsonValueKind.String => p.Value.GetString(),
                        JsonValueKind.True   => "true",
                        JsonValueKind.False  => "false",
                        _                    => p.Value.GetRawText(),
                    };
            return null;
        }
        bool OptBool(string key, bool fallback) => Opt(key) is { } v ? v.Equals("true", StringComparison.OrdinalIgnoreCase) : fallback;
        // dependsOn: the globs a passing command depends on; a glob or a list of them.
        List<string>? DependsOn()
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in item.EnumerateObject())
                if (p.Name.Equals("dependsOn", StringComparison.OrdinalIgnoreCase))
                {
                    var globs = p.Value.ValueKind switch
                    {
                        JsonValueKind.String => [p.Value.GetString()!],
                        JsonValueKind.Array when p.Value.EnumerateArray().All(g => g.ValueKind == JsonValueKind.String)
                            => p.Value.EnumerateArray().Select(g => g.GetString()!).ToList(),
                        _ => (List<string>?)null,
                    };
                    if (globs is null || globs.Count == 0 || globs.Any(string.IsNullOrWhiteSpace))
                        throw new TeamConfigException($"{at}: dependsOn is a glob or a list of globs naming the files the check depends on, e.g. dependsOn: [\"src/**\", \"tests/**\"].");
                    foreach (var glob in globs)
                        if (fuseraft.Orchestration.Validation.DependencySnapshot.Unsupported(glob) is { } why)
                            throw new TeamConfigException($"{at}: dependsOn `{glob}` {why}. Name the files with those, e.g. dependsOn: [\"src/**\", \"tests/*.py\"].");
                    return globs;
                }
            return null;
        }

        switch (check)
        {
            case "fileExists":
            {
                var path = Required(Text(), check, "a path", at);
                return new([new() { Type = "FileExists", Path = path }], $"{path} exists");
            }
            case "filesWritten":
            case "checklistComplete":
            {
                var (artName, artifact, field) = FieldRef(Required(Text(), check, "an artifact field like brief.files_to_change", at), team, at, check);
                return new([new() { Type = PredicateType(check), Source = artifact.Path, Field = field }],
                    check == "filesWritten"
                        ? $"every path listed in {artName}.{field} has been written"
                        : $"every item in {artName}.{field} is checked off");
            }
            case "commandSucceeded":
            {
                var spec = Required(Text(), check, "an artifact field like brief.verify_command, or a command pattern", at);
                var fallback = Opt("fallback");
                var dependsOn = DependsOn();
                var since = FreshnessSentence(dependsOn);
                if (TryFieldRef(spec, team, out var artName, out var artifact, out var field))
                    return new([new() { Type = PredicateType(check), PatternSource = artifact!.Path, PatternField = field, Pattern = fallback, DependsOn = dependsOn }],
                        $"the command in {artName}.{field} ran in a shell tool and succeeded{since}", CommandIdentityGuidance + " " + ExitStatusGuidance + " " + FreshnessGuidance);
                return new([new() { Type = PredicateType(check), Pattern = spec, DependsOn = dependsOn }],
                    $"a shell command matching `{spec}` ran and succeeded{since}", CommandIdentityGuidance + " " + ExitStatusGuidance + " " + FreshnessGuidance);
            }
            case "testReport":
            {
                var artName = Required(Text(), check, "the test report's artifact name", at);
                if (!team.Artifacts.TryGetValue(artName, out var artifact))
                    throw new TeamConfigException($"{at}: testReport names '{artName}', which isn't declared under artifacts.");
                state.NoteTestReport(artifact.Path, at);
                var noFailures    = OptBool("noFailures", true);
                var hasAssertions = OptBool("hasAssertions", true);
                var dependsOn = DependsOn();
                return new([new() { Type = PredicateType(check), Path = artifact.Path, NoFailures = noFailures, HasAssertions = hasAssertions, DependsOn = dependsOn }],
                    $"`{artName}` exists" + (noFailures ? ", reports no failures" : "") +
                    (hasAssertions ? ", and every PASS cites a command this run ran that exited 0" + FreshnessSentence(dependsOn) : ""),
                    hasAssertions ? TestReportGuidance(artName) + " " + ExitStatusGuidance + " " + FreshnessGuidance : null);
            }
            case "relatedTestsPass":
                state.NeedsTestSelector(at);
                return new([new() { Type = PredicateType(check) }], "the tests related to the files you changed pass");
            case "anyFileWritten":
                return Validator(ValidatorNames.RequireWriteFile, Opt("fallback"), "you wrote at least one file since you took over");
            case "reviewJudgement":
                if (Text() is { } reviewArt) NoteBriefArtifact(reviewArt, team, at, state, check);
                return Validator(ValidatorNames.RequireReviewJudgement, null, "your review states a verdict backed by evidence") with
                {
                    Guidance = ReviewJudgementGuidance,
                };
            case "acceptanceCriteriaPassed":
            {
                var art = Required(Text(), check, "the brief's artifact name", at);
                NoteBriefArtifact(art, team, at, state, check);
                return Validator(ValidatorNames.RequireAcceptanceCriteriaPassed, null, $"every acceptance criterion in `{art}` has passed") with
                {
                    Guidance = AcceptanceCriteriaGuidance,
                };
            }
            case "sessionContextWritten":
                return Validator(ValidatorNames.RequireSessionContextWrite, null, "you wrote a session context summary with session_context_write");
            case "noRepeatedShellFailures":
                return Validator(ValidatorNames.BlockOnConsecutiveFail, Text(), "your last shell runs are not failing repeatedly");
        }
        throw new TeamConfigException(fuseraft.Core.NearMiss.Suggest(check, Names.Concat(team.Artifacts.Keys)) is { } near
            ? $"{at}: unknown check '{check}'. Did you mean '{near}'?"
            : $"{at}: unknown check '{check}'.");
    }

    // RequireReviewJudgementValidator parses this mechanically; looser wording let models drift from the
    // shape and fail the same gate on every retry.
    private const string ReviewJudgementGuidance =
        "Your review verdict: before you hand off, end your reply with a fenced ```json block (not prose) shaped " +
        "`{\"review\": [{\"criterion\": \"...\", \"verdict\": \"PASS\", \"evidence\": \"...\"}]}`. " +
        "Give one entry per acceptance criterion in the brief; fewer entries than criteria fails the check. " +
        "Each entry needs the criterion, a verdict of exactly PASS or FAIL, and evidence naming what you ran or inspected. " +
        "If you hand off without writing that reply text, pass the same JSON as handoff's `report` argument; a review " +
        "written only in your reasoning can't be checked. " +
        "Any PASS needs a shell_run that succeeded since you took over. " +
        "If any criterion is FAIL, don't approve: take the route that sends the work back.";

    // The engine matches each claimed command, whitespace aside, against the commands this session saved; a Tester that
    // ran one command for the whole suite but wrote a narrower per-test command on each row tripped it on every row.
    private static string TestReportGuidance(string artName) =>
        $"Commands in `{artName}`: each PASS result's command must be the exact shell command you ran for it, copied verbatim, " +
        "and that command must have exited 0. Commands are compared whole: same text, whitespace aside, case kept. " +
        "A PASS with no command fails the check. " +
        "If one command covered several results (a whole test file or folder), repeat that same command on each of them. " +
        "A narrower or shortened command you never ran, such as one with a single test's selector added or flags left out, " +
        "fails the check. For a test that expects a failure, don't use `!`: it passes when the program crashes or can't " +
        "start. Run the command itself, mark the result PASS, and add `\"expected_exit_code\"` (1-125) and " +
        "`\"expected_output\"` (text the expected failure prints, such as its error message); the run must match both.";

    private static string FreshnessSentence(List<string>? dependsOn) => dependsOn is null
        ? ", with no file changed since it ran"
        : $", with nothing under {string.Join(", ", dependsOn.Select(g => $"`{g}`"))} changed since it ran";

    // A pass shows the files as they were when it ran; the gate checks nothing it covers changed since (EvidenceFreshness).
    private const string FreshnessGuidance =
        "A passing run counts only while the files it checked are as they were when it ran: after you change a file, run " +
        "the command again before you hand off. Writing a team artifact (the brief, a report) doesn't count as a change.";

    // Commands are matched whole (CommandIdentity): a run that only contains the command, or differs in case, isn't it.
    private const string CommandIdentityGuidance =
        "Run the command exactly as it's written, as a command of its own: a longer command that contains it, or one that " +
        "differs in case, doesn't count; whitespace doesn't matter.";

    private const string AcceptanceCriteriaGuidance =
        "Acceptance criteria with `expected_output_contains`: each is verified only by its own `test_command`. Run that " +
        "command exactly as written, on its own, in the foreground; it must exit 0 (no `; echo` after the test) and print " +
        "the expected text, case kept. Its last run decides. Output from another " +
        "command never counts, so a criterion written with `expected_output_contains` also needs a `test_command` (to " +
        "check a file's text: `grep -F -- 'text' path`); one no command can show leaves out `expected_output_contains`. " +
        "A run counts only while no file it depends on has changed since it ran: run it again after your last change. A " +
        "criterion may list the files it depends on as `depends_on` globs (`[\"src/**\"]`: `*` and `**` only, under the work " +
        "folder, each matching a file), so other edits leave its run passing.";

    // Gates read a command's exit code, so a run whose code can't show a failure, or that never reports one, isn't a pass.
    private const string ExitStatusGuidance =
        "Commands that count as passing: run them with shell_run or shell_run_script so they finish and report an exit code; " +
        "a shell_run_background job never counts. Don't let a failure exit 0: no `|| true` or `|| echo`, no trailing `echo`, " +
        "and no pipe into `tail`, `grep` or `tee` unless the command starts with `set -o pipefail`. Every program in the command " +
        "must be able to fail it: join them with `&&` or start with `set -e`, and don't run the test through `eval` of a built " +
        "string or under a trap that exits. A script counts as the whole script, cited as it ran; the commands inside it have " +
        "no exit code of their own.";

    private static CompiledCheck Validator(string name, string? pattern, string description) =>
        new([new() { Type = "Validator", Validator = name, Pattern = pattern }], description);

    private static void NoteBriefArtifact(string artName, TeamConfig team, string at, TeamCompileState state, string check)
    {
        if (!team.Artifacts.TryGetValue(artName, out var artifact))
            throw new TeamConfigException($"{at}: {check} names '{artName}', which isn't declared under artifacts.");
        state.NoteBrief(artName, artifact.Path, at);
    }

    private static string Required(string? value, string check, string what, string at) =>
        value is { Length: > 0 } v ? v : throw new TeamConfigException($"{at}: {check} needs {what}.");

    private static (string Name, ArtifactConfig Artifact, string Field) FieldRef(string spec, TeamConfig team, string at, string check) =>
        TryFieldRef(spec, team, out var name, out var artifact, out var field)
            ? (name!, artifact!, field!)
            : throw new TeamConfigException(
                $"{at}: {check} expects '<artifact>.<field>', and '{spec}' doesn't name a declared artifact. " +
                $"Declared: {string.Join(", ", team.Artifacts.Keys)}.");

    private static bool TryFieldRef(string spec, TeamConfig team, out string? name, out ArtifactConfig? artifact, out string? field)
    {
        name = null; artifact = null; field = null;
        var dot = spec.IndexOf('.');
        if (dot <= 0 || dot == spec.Length - 1) return false;
        var candidate = spec[..dot];
        if (!team.Artifacts.TryGetValue(candidate, out artifact)) return false;
        name  = candidate;
        field = spec[(dot + 1)..];
        return true;
    }

    // Runtime predicate types keep their engine names (FilesWritten), whatever case the file used.
    private static string PredicateType(string check) => char.ToUpperInvariant(check[0]) + check[1..];

    internal static string Canonical(string name) => Options.Keys.First(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static TeamConfigException Unknown(string name, TeamConfig team, string at) =>
        new($"{at}: '{name}' is neither a declared artifact nor a check. " +
            (fuseraft.Core.NearMiss.Suggest(name, Names.Concat(team.Artifacts.Keys)) is { } near ? $"Did you mean '{near}'? " : "") +
            (team.Artifacts.Count > 0 ? $"Artifacts: {string.Join(", ", team.Artifacts.Keys)}. " : "") +
            $"Checks: {string.Join(", ", Names)}.");
}
