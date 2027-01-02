using fuseraft.Orchestration.Contracts;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;

namespace fuseraft.Orchestration.Validation;

/// <summary>Blocks a handoff until each acceptance criterion with <c>expected_output_contains</c> is verified by the last saved run of its own <c>test_command</c> this session.</summary>
// Attribution is the point: without a named command, any output holding the text counted, including a `cat` of the brief
// that defines it. Criteria without expected_output_contains are left to the reviewer.
public sealed class RequireAcceptanceCriteriaPassedValidator(
    string briefPath,
    string? changeLogPath = null,
    IReadOnlyList<string>? artifactPaths = null,
    string? workRoot = null,
    string? sessionId = null) : IRoutingValidator
{
    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    public async Task<RoutingValidationResult> ValidateAsync(
        IList<ChatMessage> history,
        CancellationToken cancellationToken = default)
    {
        // 1. Brief must exist.
        if (!File.Exists(briefPath))
            return RoutingValidationResult.Fail(
                $"Handoff blocked: '{briefPath}' does not exist. Write the brief first.");

        // 2. Parse brief.json.
        JsonNode? root;
        try
        {
            var json = await File.ReadAllTextAsync(briefPath, cancellationToken);
            root = JsonNode.Parse(AgentJson.Repair(json));
        }
        catch (Exception ex)
        {
            return RoutingValidationResult.Fail(
                $"Handoff blocked: could not parse '{briefPath}': {ex.Message}");
        }

        // 3. Extract testable criteria — those with expected_output_contains set.
        var testable = ParseTestableCriteria(root?["acceptance_criteria"]);

        // No machine-testable criteria → nothing to check here.
        if (testable.Count == 0)
            return RoutingValidationResult.Pass();

        // 4. This session's saved runs: a stop drops what it lost, and a parallel batch adds its saved branches.
        var workFolder = workRoot ?? Directory.GetCurrentDirectory();
        var log = changeLogPath is not null ? await LoadLogAsync(changeLogPath, cancellationToken) : new ChangeLog();
        var evidence = new CommandEvidence(CommandEvidence.FromChangeLog(log, sessionId), new EvidenceFreshness(EvidenceFreshness.FromChangeLog(log, sessionId), workFolder));
        VerificationScope ScopeOf(TestableCriterion c) =>
            VerificationScope.For(c.DependsOn, artifactPaths ?? [.. new[] { briefPath, changeLogPath }.OfType<string>()], workFolder);

        // 5. Each criterion is met only by its own test_command: the last run of exactly that command exited 0 with a
        //    status that shows a failure, and printed the expected text. Output from anything else (a `cat` of the
        //    brief, an `echo`, another criterion's test) can't be tied to it.
        var unsatisfied = new List<(TestableCriterion Criterion, string Why)>();
        foreach (var criterion in testable)
            if (Problem(criterion, evidence, ScopeOf(criterion)) is { } why)
                unsatisfied.Add((criterion, why));

        if (unsatisfied.Count == 0)
            return RoutingValidationResult.Pass();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Handoff blocked: {unsatisfied.Count} acceptance criteria have not been verified by their own test_command this session:");
        sb.AppendLine();
        foreach (var (c, why) in unsatisfied)
        {
            sb.AppendLine($"  ✗ {c.CriterionText}: {why}");
            if (!string.IsNullOrWhiteSpace(c.TestCommand))
                sb.AppendLine($"    Run: {c.TestCommand}\n    Expected in its output: \"{c.ExpectedOutputContains}\"");
        }
        sb.AppendLine();
        sb.AppendLine("A criterion with expected_output_contains is verified only by its test_command:");
        sb.AppendLine("  1. Run each criterion's test_command exactly as written, on its own, with shell_run, in the foreground.");
        sb.AppendLine("  2. It must exit 0 and print the expected text (case kept), after your last change to the files it depends on (its depends_on globs, or any file but the team's artifacts): its last run decides.");
        sb.AppendLine("  3. Don't hide a failure: no `; echo`, no `|| true`, no pipe without `set -o pipefail`.");
        sb.AppendLine("  4. A criterion with no test_command needs one in the brief: the command whose output shows it (to check a file's text, `grep -F -- 'text' path`). A criterion that no command can show is written without expected_output_contains, for the reviewer.");
        sb.AppendLine("  5. Then hand off again.");
        return RoutingValidationResult.Fail(sb.ToString().TrimEnd());
    }

    // Why the evidence doesn't verify the criterion, or null when it does.
    private static string? Problem(TestableCriterion c, CommandEvidence evidence, VerificationScope scope)
    {
        // An unreadable depends_on doesn't fall back to the rule for a criterion that lists none.
        if (c.DependsOnProblem is { } unreadable)
            return $"its depends_on {unreadable}: list the files it depends on as globs, with `*` and `**` only, such as [\"src/**\"]";
        // A brief is written by an agent, so its depends_on reads only the work folder: not a probe of files elsewhere.
        if (scope.DependsOn.FirstOrDefault(scope.IsOutsideRoot) is { } outside)
            return $"its depends_on `{outside}` is outside the work folder ({scope.Root}); list files under it";
        if (string.IsNullOrWhiteSpace(c.TestCommand))
            return "names no test_command, so no run can be tied to it (any command that prints the text, even one that shows the brief, would do)";
        var key = CommandIdentity.Key(c.TestCommand);
        if (evidence.Last(key) is not { } last)
            return evidence.Started.Contains(key) ? "its test_command only started in the background (shell_run_background), which records no exit status"
                : evidence.Lines.Contains(key) ? "its test_command ran inside a longer script or command, whose lines have no exit status of their own"
                : evidence.NearMiss(key) is { } near ? $"its test_command never ran this run; `{near}` did, and only the command itself counts (whole, case kept)"
                : "its test_command never ran this run";
        if (evidence.LastRunProblem(key) is { } failed)
            return $"its test_command {failed}";
        var output = last.Output ?? "";
        if (output.Contains(c.ExpectedOutputContains, StringComparison.Ordinal))
            return evidence.FreshnessProblem(key, scope) is { } stale
                ? $"its test_command passed, but {stale}" +
                  (scope.DependsOn.Count > 0 ? $" (the criterion depends on {string.Join(", ", scope.DependsOn.Select(g => $"`{g}`"))})" : "")
                : null;
        return output.Contains(c.ExpectedOutputContains, StringComparison.OrdinalIgnoreCase)
            ? $"its test_command exited 0, but its output has \"{c.ExpectedOutputContains}\" only in another case"
            : $"its test_command exited 0, but its output doesn't contain \"{c.ExpectedOutputContains}\" (the first and last {fuseraft.Orchestration.Tracking.OutputExcerpt.Half} characters are kept)";
    }

    private static async Task<ChangeLog> LoadLogAsync(string logPath, CancellationToken ct)
    {
        if (!File.Exists(logPath)) return new ChangeLog();
        try { return JsonSerializer.Deserialize<ChangeLog>(await File.ReadAllTextAsync(logPath, ct), JsonOpts) ?? new ChangeLog(); }
        catch { return new ChangeLog(); }
    }

    // Parses the acceptance_criteria node — supports plain string arrays and object arrays.
    // Returns only the criteria that have expected_output_contains set.
    /// <summary>Every depends_on glob the brief's criteria list; none when it can't be read.</summary>
    internal static IReadOnlyList<string> DeclaredDependsOn(string briefPath)
    {
        try
        {
            if (!File.Exists(briefPath)) return [];
            var root = JsonNode.Parse(AgentJson.Repair(File.ReadAllText(briefPath)));
            return [.. ParseTestableCriteria(root?["acceptance_criteria"]).SelectMany(c => c.DependsOn ?? [])];
        }
        catch { return []; }
    }

    private static List<TestableCriterion> ParseTestableCriteria(JsonNode? node)
    {
        var result = new List<TestableCriterion>();
        if (node is not JsonArray arr) return result;

        foreach (var item in arr)
        {
            if (item is null) continue;

            if (item is JsonObject obj)
            {
                var expectedOutput = obj["expected_output_contains"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(expectedOutput)) continue;

                var dependsOn = obj["depends_on"] switch
                {
                    null => null,
                    JsonValue v when v.TryGetValue<string>(out var glob) => [glob],
                    JsonArray globs when globs.Count > 0 && globs.All(g => g is JsonValue gv && gv.TryGetValue<string>(out _)) =>
                        globs.Select(g => g!.GetValue<string>()).ToList(),
                    _ => (List<string>?)null,
                };
                var dependsOnProblem = obj["depends_on"] is not null && dependsOn is null
                    ? "isn't a glob or a list of globs"
                    : dependsOn?.Select(g => DependencySnapshot.Unsupported(g) is { } why ? $"`{g}` {why}" : null).FirstOrDefault(w => w is not null);
                result.Add(new TestableCriterion(
                    CriterionText:        obj["criterion"]?.GetValue<string>()    ?? "(unnamed)",
                    TestCommand:          obj["test_command"]?.GetValue<string>(),
                    ExpectedOutputContains: expectedOutput,
                    DependsOn:            dependsOnProblem is null ? dependsOn : null,
                    DependsOnProblem:     dependsOnProblem));
            }
            // Plain strings have no expected_output_contains — not machine-testable.
        }

        return result;
    }

    private sealed record TestableCriterion(
        string  CriterionText,
        string? TestCommand,
        string  ExpectedOutputContains,
        IReadOnlyList<string>? DependsOn = null,
        string? DependsOnProblem = null);
}
