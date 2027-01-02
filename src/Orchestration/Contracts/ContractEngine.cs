using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Orchestration.Tracking;
using fuseraft.Orchestration.Validation;

namespace fuseraft.Orchestration.Contracts;

/// <summary>
/// Evaluates named <see cref="ContractConfig"/> definitions against observable evidence
/// (disk artifacts, the change log, and the evidence graph) without making any LLM calls.
///
/// <para>
/// Contracts are composable, reusable transition gates. Each predicate in a contract's
/// <c>Requires</c> list must hold for the contract to be satisfied. All predicates use
/// AND semantics — a single failing predicate fails the whole contract.
/// </para>
///
/// <para>
/// When an <see cref="EvidenceStore"/> is configured, predicates query the typed evidence
/// graph for richer, more accurate results. When not configured, predicates fall back to
/// reading the flat <c>changes.json</c> log directly.
/// </para>
///
/// <para>
/// Call <see cref="EvaluateAsync"/> from a <see cref="ContractValidator"/> to integrate
/// contracts into the existing routing validation pipeline.
/// </para>
/// </summary>
public sealed class ContractEngine
{
    private readonly IReadOnlyDictionary<string, ContractConfig> _contracts;
    private readonly ValidationConfig? _validationConfig;
    private readonly EvidenceStore? _evidenceStore;
    private readonly TestSelectorConfig? _testSelector;
    private readonly string? _sandboxRoot;
    private readonly string _sessionId;
    private readonly Func<ContractPredicate, IRoutingValidator?>? _validatorFactory;

    private static readonly JsonSerializerOptions JsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    public ContractEngine(
        IEnumerable<ContractConfig> contracts,
        ValidationConfig? validationConfig = null,
        EvidenceStore? evidenceStore = null,
        TestSelectorConfig? testSelector = null,
        string? sandboxRoot = null,
        string? sessionId = null,
        Func<ContractPredicate, IRoutingValidator?>? validatorFactory = null)
    {
        _validatorFactory = validatorFactory;
        _contracts        = contracts.ToDictionary(
            c => c.Name,
            c => c,
            StringComparer.OrdinalIgnoreCase);
        _validationConfig = validationConfig;
        _evidenceStore    = evidenceStore;
        _testSelector     = testSelector;
        _sandboxRoot      = sandboxRoot;
        _sessionId        = sessionId ?? string.Empty;
    }

    private string Expand(string path) => FuseraftPaths.ExpandSessionId(path, _sessionId);

    /// <summary>Names of all contracts known to this engine.</summary>
    public IReadOnlyList<string> ContractNames => [.. _contracts.Keys];

    /// <summary>The evidence store this engine queries. Exposed for snapshot use.</summary>
    internal EvidenceStore? EvidenceStore => _evidenceStore;

    /// <summary>
    /// Evaluates all predicates in the named contract.
    /// Returns <c>(true, null)</c> when all predicates pass; otherwise returns
    /// <c>(false, errorMessage)</c> with a human-readable explanation of the first
    /// failing predicate.
    /// </summary>
    public Task<(bool Satisfied, string? ErrorMessage)> EvaluateAsync(
        string contractName,
        CancellationToken cancellationToken = default)
        => EvaluateAsync(contractName, history: null, cancellationToken);

    /// <summary>Evaluates the named contract; <paramref name="history"/> feeds <c>Validator</c> predicates.</summary>
    public async Task<(bool Satisfied, string? ErrorMessage)> EvaluateAsync(
        string contractName,
        IList<ChatMessage>? history,
        CancellationToken cancellationToken = default)
    {
        if (!_contracts.TryGetValue(contractName, out var contract))
            return (false,
                $"Contract error: unknown contract '{contractName}'. Contracts come from each edge's requires: list; this is a compiler bug, please report it.");

        foreach (var predicate in contract.Requires)
        {
            var (ok, msg) = await EvaluatePredicateAsync(predicate, contractName, history, cancellationToken);
            if (!ok)
                return (false, msg);
        }

        return (true, null);
    }

    // Dispatches to the appropriate predicate evaluator based on Type.
    private async Task<(bool Ok, string? Error)> EvaluatePredicateAsync(
        ContractPredicate pred,
        string contractName,
        IList<ChatMessage>? history,
        CancellationToken cancellationToken)
    {
        return pred.Type.ToLowerInvariant() switch
        {
            "shape"              => await EvaluateShapeAsync(pred, contractName, cancellationToken),
            "validator"          => await EvaluateValidatorAsync(pred, contractName, history, cancellationToken),
            "fileswritten"       => await EvaluateFilesWrittenAsync(pred, contractName, cancellationToken),
            "checklistcomplete"  => await EvaluateChecklistCompleteAsync(pred, contractName, cancellationToken),
            "commandsucceeded"   => await EvaluateCommandSucceededAsync(pred, contractName, cancellationToken),
            "fileexists"         => EvaluateFileExists(pred, contractName),
            "testreport"         => await EvaluateTestReportAsync(pred, contractName, cancellationToken),
            "relatedtestspass"   => await EvaluateRelatedTestsPassAsync(contractName, cancellationToken),
            _ => (false, $"Contract '{contractName}' error: unknown predicate type '{pred.Type}'. Valid: FilesWritten, ChecklistComplete, CommandSucceeded, FileExists, TestReport, RelatedTestsPass, Shape, Validator.")
        };
    }

    // FilesWritten

    private async Task<(bool, string?)> EvaluateFilesWrittenAsync(
        ContractPredicate pred,
        string contractName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pred.Source) || string.IsNullOrWhiteSpace(pred.Field))
            return (false,
                $"Contract '{contractName}' config error: FilesWritten requires 'Source' (JSON path) and 'Field' (array field name).");

        if (string.IsNullOrWhiteSpace(_sessionId) &&
            pred.Source.Contains("{session_id}", StringComparison.Ordinal))
            return (false,
                $"Contract '{contractName}' failed — source path '{pred.Source}' contains '{{session_id}}' but " +
                $"no session ID is set. This is a fuseraft-cli internal error — " +
                $"the orchestrator should have called SetSessionId before starting the session.");

        var source = Expand(pred.Source);

        if (!File.Exists(source))
            return (false,
                $"Contract '{contractName}' failed: FilesWritten source '{source}' does not exist. Write it before handing off.");

        // Parse the source file and extract the array field.
        List<string> expectedPaths;
        try
        {
            var raw = TryUnwrapDoubleSerializedJson(await File.ReadAllTextAsync(source, ct));
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (!root.TryGetProperty(pred.Field, out var fieldEl) &&
                !root.TryGetProperty(pred.Field.ToLowerInvariant(), out fieldEl))
            {
                return (false,
                    $"Contract '{contractName}' failed: '{source}' has no field '{pred.Field}'.");
            }

            expectedPaths = [];
            foreach (var item in fieldEl.EnumerateArray())
            {
                // Support both plain strings and objects with a "path" property.
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) expectedPaths.Add(PathHelpers.NormalizePath(s));
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    if (item.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
                    {
                        var s = pathEl.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) expectedPaths.Add(PathHelpers.NormalizePath(s));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            return (false,
                $"Contract '{contractName}' error: could not parse '{source}': {ex.Message}");
        }

        if (expectedPaths.Count == 0)
            return (true, null); // nothing to check

        // A question about this run's work, answered by its evidence: a listed file that merely exists (from before the
        // run, or from a try a stop lost) wasn't written by it.
        if (!EvidenceConfigured) return (false, NoEvidenceError(contractName));
        var written = await LoadWrittenFilesAsync(ct);

        var missing = expectedPaths
            .Where(req => !written.Any(w => PathHelpers.PathsMatch(w, req)))
            .ToList();

        if (missing.Count == 0)
            return (true, null);

        return (false,
            $"Contract '{contractName}' failed — files from '{source}'['{pred.Field}'] not written this run:\n" +
            string.Join("\n", missing.Select(f => $"  ✗ {f}")) +
            NotWrittenSteps);
    }

    // ChecklistComplete

    private static readonly HashSet<string> ChecklistFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".js", ".jsx", ".json", ".yaml", ".yml",
        ".md", ".txt", ".go", ".py", ".rb", ".rs", ".cpp", ".c", ".h",
        ".java", ".xml", ".csproj", ".sln", ".sh", ".ps1", ".toml", ".cfg", ".ini"
    };

    private async Task<(bool, string?)> EvaluateChecklistCompleteAsync(
        ContractPredicate pred,
        string contractName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pred.Source) || string.IsNullOrWhiteSpace(pred.Field))
            return (false,
                $"Contract '{contractName}' config error: ChecklistComplete requires 'Source' (JSON path) and 'Field' (array field name).");

        var source = Expand(pred.Source);

        if (!File.Exists(source))
            return (false,
                $"Contract '{contractName}' failed: ChecklistComplete source '{source}' does not exist.");

        List<string> checklistItems;
        try
        {
            var raw = TryUnwrapDoubleSerializedJson(await File.ReadAllTextAsync(source, ct));
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;

            if (!root.TryGetProperty(pred.Field, out var fieldEl) &&
                !root.TryGetProperty(pred.Field.ToLowerInvariant(), out fieldEl))
                return (true, null); // no checklist — nothing to check

            checklistItems = [];
            foreach (var item in fieldEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) checklistItems.Add(s);
                }
            }
        }
        catch (Exception ex)
        {
            return (false,
                $"Contract '{contractName}' error: could not parse '{source}': {ex.Message}");
        }

        if (checklistItems.Count == 0)
            return (true, null);

        // Extract file-path tokens from each checklist step.
        // A token is a file path when it ends with a recognized source-file extension.
        // We intentionally do NOT match on '/' alone — that would treat package-group
        // notation ("typer/rich/langchain"), directory paths ("src/lily/defaults/"), and
        // URLs as required file artifacts, producing false ImplementationComplete failures.
        var filePaths = checklistItems
            .SelectMany(item => item.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(token => ChecklistFileExtensions.Contains(Path.GetExtension(token)))
            .Select(PathHelpers.NormalizePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (filePaths.Count == 0)
            return (true, null); // no file-path steps — nothing to enforce

        var written = await LoadWrittenFilesAsync(ct);

        if (!EvidenceConfigured) return (false, NoEvidenceError(contractName));
        var missing = filePaths
            .Where(req => !written.Any(w => PathHelpers.PathsMatch(w, req)))
            .ToList();

        if (missing.Count == 0)
            return (true, null);

        return (false,
            $"Contract '{contractName}' failed — checklist file steps from '{source}'['{pred.Field}'] not written this run:\n" +
            string.Join("\n", missing.Select(f => $"  ✗ {f}")) +
            NotWrittenSteps);
    }

    private const string NotWrittenSteps =
        "\n\nA file that already exists counts only once this run writes it.\n" +
        "  1. Write or patch each file listed with write_file or patch_file.\n" +
        "  2. If one needs no change, take it out of the list in the brief.\n" +
        "  3. Hand off again.";

    // CommandSucceeded

    private async Task<(bool, string?)> EvaluateCommandSucceededAsync(
        ContractPredicate pred,
        string contractName,
        CancellationToken ct)
    {
        // Resolve the match pattern — either a literal value or read from a JSON field.
        string? pattern = pred.Pattern;

        if (!string.IsNullOrWhiteSpace(pred.PatternField))
        {
            var rawSourcePath = pred.PatternSource
                ?? _validationConfig?.BriefPath
                ?? FuseraftPaths.LocalBrief;

            if (string.IsNullOrWhiteSpace(_sessionId) &&
                rawSourcePath.Contains("{session_id}", StringComparison.Ordinal))
                return (false,
                    $"Contract '{contractName}' failed — source path '{rawSourcePath}' contains '{{session_id}}' but " +
                    $"no session ID is set. This is a fuseraft-cli internal error — " +
                    $"the orchestrator should have called SetSessionId before starting the session.");

            var sourcePath = Expand(rawSourcePath);

            if (!File.Exists(sourcePath))
                return (false,
                    $"Contract '{contractName}' failed: PatternSource '{sourcePath}' does not exist. " +
                    $"The Planner must write '{pred.PatternField}' to this file before the Developer hands off.");

            try
            {
                var raw = TryUnwrapDoubleSerializedJson(await File.ReadAllTextAsync(sourcePath, ct));
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;

                if (!root.TryGetProperty(pred.PatternField, out var fieldEl) &&
                    !root.TryGetProperty(pred.PatternField.ToLowerInvariant(), out fieldEl))
                {
                    return (false,
                        $"Contract '{contractName}' failed: '{sourcePath}' has no field '{pred.PatternField}'. " +
                        $"The Planner must include '{pred.PatternField}' in the brief (e.g. the command to check or run the implementation).");
                }

                pattern = fieldEl.ValueKind == JsonValueKind.String ? fieldEl.GetString() : null;
            }
            catch (Exception ex)
            {
                return (false,
                    $"Contract '{contractName}' error: could not read '{sourcePath}': {ex.Message}");
            }
        }

        // When PatternField was specified but resolved to nothing, fall back to the literal
        // Pattern if one was also provided — this lets configs provide both as a safety net.
        var fromField = !string.IsNullOrWhiteSpace(pred.PatternField) && !string.IsNullOrWhiteSpace(pattern);
        if (string.IsNullOrWhiteSpace(pattern) && !string.IsNullOrWhiteSpace(pred.Pattern))
            pattern = pred.Pattern;

        if (string.IsNullOrWhiteSpace(pattern))
            return (false,
                $"Contract '{contractName}' config error: CommandSucceeded requires 'Pattern' or 'PatternField' (pointing to a non-empty string field in the brief).");

        // The commands that would satisfy it, each compared whole (CommandIdentity): the pattern itself and, in a literal
        // pattern, each part between single `|`s. A command read from an artifact field is one command, pipes and all.
        // A field holding \" (the Planner encoded its JSON twice) also stands for the command with plain quotes.
        var wanted = new List<string> { CommandIdentity.Key(pattern) };
        if (fromField && pattern.Contains("\\\""))
            wanted.Add(CommandIdentity.Key(pattern.Replace("\\\"", "\"")));
        var parts = fromField ? [] : AlternativeSeparator.Split(pattern).Select(CommandIdentity.Key).Where(k => k.Length > 0).ToList();
        wanted.AddRange(parts);
        wanted = wanted.Distinct(StringComparer.Ordinal).ToList();
        var toRun = parts.Count > 1 ? string.Join(" or ", parts.Select(p => $"`{p}`")) : $"`{wanted[^1]}`";

        var evidence = await LoadCommandEvidenceAsync(ct);
        var resolvedFrom = pred.PatternField is not null
            ? $" (read from '{Expand(pred.PatternSource ?? _validationConfig?.BriefPath ?? FuseraftPaths.LocalBrief)}' field '{pred.PatternField}')"
            : string.Empty;

        // A pass shows the files as they were when it ran: it counts only while nothing it depends on has changed since.
        var scope = ScopeOf(pred);
        var passing = wanted.Where(evidence.Passed.Contains).Select(w => (Command: w, Stale: evidence.FreshnessProblem(w, scope))).ToList();
        if (passing.Any(p => p.Stale is null))
            return (true, null);
        if (passing.Count > 0)
            return (false,
                $"Contract '{contractName}' failed — `{passing[0].Command}`{resolvedFrom} passed, but {passing[0].Stale}" +
                (scope.DependsOn.Count > 0 ? $" (it depends on {string.Join(", ", scope.DependsOn.Select(g => $"`{g}`"))})" : "") + ".\n\n" +
                $"Run exactly {toRun} again, after your last change, as a command of its own, and confirm it exits 0 before handing off.");

        var why = wanted.Select(w =>
                evidence.NotEvidence.TryGetValue(w, out var verdict) ? $"`{w}` ran, but it {CommandEvidence.Why(verdict)}. Run it as a plain command so a failure shows in the exit code."
                : evidence.LastRunProblem(w) is { } failed ? $"`{w}` {failed}; a command's last run decides."
                : evidence.Started.Contains(w) ? $"`{w}` only started in the background (shell_run_background), which records no exit status. Run it in the foreground."
                : evidence.Lines.Contains(w) ? $"`{w}` ran inside a longer script or command, whose lines have no exit status of their own. Run it on its own."
                : w.Contains("...") ? $"`{w}` is abbreviated: no command that ran can be it. Write the command out in full where it's read from, and run that."
                : evidence.NearMiss(w) is { } near ? $"`{near}` ran, but the check needs `{w}` itself: the same text, whitespace aside and case kept. Run it on its own."
                : null)
            .FirstOrDefault(m => m is not null) is { } hint ? "\n\n" + hint : "";

        return (false,
            $"Contract '{contractName}' failed — `{pattern}`{resolvedFrom} didn't run and exit 0 this run." + why + "\n\n" +
            $"Run exactly {toRun} with shell_run, as a command of its own, and confirm it exits 0 before handing off.");
    }

    // FileExists

    private async Task<(bool, string?)> EvaluateShapeAsync(
        ContractPredicate pred,
        string contractName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pred.Path) || string.IsNullOrWhiteSpace(pred.Shape))
            return (false, $"Contract '{contractName}' config error: Shape requires 'Path' and 'Shape'.");

        var path = Expand(pred.Path);
        if (!File.Exists(path))
            return (false, $"Contract '{contractName}' failed: '{path}' does not exist. Write it with write_file before handing off.");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(TryUnwrapDoubleSerializedJson(await File.ReadAllTextAsync(path, ct))); }
        catch (JsonException ex)
        {
            return (false, $"Contract '{contractName}' failed: '{path}' is not valid JSON ({ex.Message}). Rewrite it as JSON.");
        }

        using (doc)
        using (var shapeDoc = JsonDocument.Parse(pred.Shape))
        {
            var errors = ArtifactShape.Check(doc.RootElement, shapeDoc.RootElement);
            if (errors.Count == 0) return (true, null);
            return (false,
                $"Contract '{contractName}' failed: '{path}' doesn't match its declared shape.\n" +
                string.Join("\n", errors.Take(10).Select(e => $"  - {e}")) +
                "\nFix the file with write_file, then hand off again.");
        }
    }

    private async Task<(bool, string?)> EvaluateValidatorAsync(
        ContractPredicate pred,
        string contractName,
        IList<ChatMessage>? history,
        CancellationToken ct)
    {
        var validator = _validatorFactory?.Invoke(pred);
        if (validator is null)
            return (false, $"Contract '{contractName}' config error: validator '{pred.Validator}' is not available.");

        var result = await validator.ValidateAsync(history ?? [], ct);
        return result.IsValid ? (true, null) : (false, result.ErrorMessage);
    }

    private (bool, string?) EvaluateFileExists(ContractPredicate pred, string contractName)
    {
        if (string.IsNullOrWhiteSpace(pred.Path))
            return (false,
                $"Contract '{contractName}' config error: FileExists requires 'Path'.");

        // Guard: if the path template uses {session_id} but no session ID was injected,
        // Expand() would silently produce a mangled path like "sessions//brief.json".
        // Surface the config error explicitly instead so the operator can investigate.
        if (string.IsNullOrWhiteSpace(_sessionId) &&
            pred.Path.Contains("{session_id}", StringComparison.Ordinal))
            return (false,
                $"Contract '{contractName}' failed — path '{pred.Path}' contains '{{session_id}}' but " +
                $"no session ID is set. This is a fuseraft-cli internal error — " +
                $"the orchestrator should have called SetSessionId before starting the session. " +
                $"Do NOT create a directory literally named '{{session_id}}'.");

        var path = Expand(pred.Path);

        if (File.Exists(path))
            return (true, null);

        return (false,
            $"Contract '{contractName}' failed — '{path}' does not exist. Create it before handing off.");
    }

    // TestReport

    private async Task<(bool, string?)> EvaluateTestReportAsync(
        ContractPredicate pred,
        string contractName,
        CancellationToken ct)
    {
        var reportPath = Expand(_validationConfig?.TestReportPath ?? FuseraftPaths.LocalTestReport);

        if (!File.Exists(reportPath))
        {
            var criteria = await TryReadAcceptanceCriteriaAsync(ct);
            return (false,
                $"Contract '{contractName}' failed — test report '{reportPath}' not found.\n\n" +
                $"Write it with write_file using this schema:\n" +
                BuildTestReportTemplate(reportPath) +
                FormatCriteriaHint(criteria, "You need one result entry per criterion."));
        }

        TestReportDoc? report;
        try
        {
            var raw = await File.ReadAllTextAsync(reportPath, ct);
            report = JsonSerializer.Deserialize<TestReportDoc>(AgentJson.Repair(raw), JsonOpts);
        }
        catch (Exception ex)
        {
            return (false,
                $"Contract '{contractName}' error: could not parse test report '{reportPath}': {ex.Message}\n\n" +
                "Rewrite it as valid JSON with write_file:\n" +
                "1. Escape quotes inside strings as \\\" and backslashes as \\\\.\n" +
                "2. Cite each result's command exactly as you ran it.\n" +
                BuildTestReportTemplate(reportPath));
        }

        if (report?.Results is null || report.Results.Count == 0)
        {
            var criteria = await TryReadAcceptanceCriteriaAsync(ct);
            var need = criteria.Count > 0 ? $"{criteria.Count}" : "one";
            return (false,
                $"Contract '{contractName}' failed — test report '{reportPath}' has no results.\n\n" +
                $"The 'results' array is empty or missing. Patch it with {need} entr{(criteria.Count == 1 ? "y" : "ies")} — " +
                $"one per acceptance criterion:\n" +
                BuildTestReportTemplate(reportPath) +
                FormatCriteriaHint(criteria, $"You need {need} result(s)."));
        }

        if (pred.NoFailures == true)
        {
            var failures = report.Results
                .Where(r => string.Equals(r.Status, "FAIL", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (failures.Count > 0)
                return (false,
                    $"Contract '{contractName}' failed — test report contains {failures.Count} FAIL result(s):\n" +
                    string.Join("\n", failures.Select(f => $"  ✗ {f.Criterion ?? "(unnamed)"}: {f.Status}")));
        }

        if (pred.HasAssertions == true)
        {
            if (!EvidenceConfigured) return (false, NoEvidenceError(contractName));

            // Commands this session saved, as they ran: only what a stop didn't lose, and nothing from an earlier session.
            // A cited command must be one of them, compared whole (CommandIdentity): a part would let `echo pytest` vouch
            // for `pytest`.
            var evidence = await LoadCommandEvidenceAsync(ct);
            var scope = ScopeOf(pred);

            var problems = new List<string>();
            foreach (var r in report.Results)
            {
                var pass = string.Equals(r.Status, "PASS", StringComparison.OrdinalIgnoreCase);
                var cited = string.IsNullOrWhiteSpace(r.Command) ? null : CommandIdentity.Key(r.Command);
                var name = r.Criterion ?? "(unnamed)";
                if (cited is null)
                {
                    if (pass) problems.Add($"  ✗ {name}: PASS names no command");
                }
                else if (pass && (r.ExpectedExitCode is not null || r.ExpectedOutput is not null))
                {
                    if ((ExpectedFailureProblem(r, cited, evidence) ?? Stale(cited)) is { } problem)
                        problems.Add($"  ✗ {name}: \"{r.Command}\" {problem}");
                }
                else if (pass && !evidence.Passed.Contains(cited))
                    problems.Add($"  ✗ {name}: \"{r.Command}\" " + (
                        evidence.NotEvidence.TryGetValue(cited, out var verdict) ? CommandEvidence.Why(verdict)
                        : evidence.LastRunProblem(cited) is { } failed ? $"{failed} (its last run decides; for a test that expects a failure, give expected_exit_code and expected_output)"
                        : evidence.Started.Contains(cited) ? "only started in the background (shell_run_background), which records no exit status"
                        : evidence.Lines.Contains(cited) ? "ran inside a longer script or command, whose lines have no exit status of their own"
                        : evidence.NearMiss(cited) is { } near ? $"never ran this run; \"{near}\" did, and a result cites the command that ran, whole, with its case"
                        : "never ran this run"));
                else if (pass && Stale(cited) is { } stale)
                    problems.Add($"  ✗ {name}: \"{r.Command}\" {stale}");
                else if (!pass && !evidence.Ran.Contains(cited))
                    problems.Add($"  ✗ {name}: \"{r.Command}\" never ran this run");
            }

            string? Stale(string cited) => evidence.FreshnessProblem(cited, scope) is { } stale ? $"passed, but {stale}" : null;

            if (problems.Count > 0)
                return (false,
                    $"Contract '{contractName}' failed — {problems.Count} test report result(s) aren't backed by a command this run ran:\n" +
                    string.Join("\n", problems) +
                    "\n\nA PASS needs the exact command, copied verbatim, that ran with shell_run in this run and exited 0.\n" +
                    "  1. Run each command you cite, or cite the one you ran; one command can back several results.\n" +
                    "  2. For a test that expects a failure, cite the command as it ran, without `!`, mark it PASS, and give `expected_exit_code` (1-125) and `expected_output` (text the expected failure prints); a run of it must match both.\n" +
                    "  3. Don't hide a failure: no `|| true`, no pipe into `tail` or `grep` without `set -o pipefail`, no trailing `echo`; join commands with `&&` or start with `set -e`. Don't run tests through `eval` of a built string or under a trap that exits.\n" +
                    "  4. Run tests in the foreground. Cite a script whole, as it ran, or run the command on its own.\n" +
                    "  5. Mark a result whose command fails FAIL, not PASS. After changing a file, run its commands again: a pass from before the change doesn't count.\n" +
                    "  6. Rewrite the report, then hand off again.");
        }

        return (true, null);
    }

    // Why a PASS for a test that expects a failure isn't backed, or null when a run of the cited command failed the way
    // the result says. An exit code alone can't tell the expected failure from a crash that exits the same way, and `!`
    // can't tell it from a command that never started, so the run must match the code and print the expected text.
    private static string? ExpectedFailureProblem(TestResultDoc r, string cited, CommandEvidence evidence)
    {
        if (r.ExpectedExitCode is not { } code)
            return "expects a failure but gives no expected_exit_code";
        if (string.IsNullOrWhiteSpace(r.ExpectedOutput))
            return "expects a failure but gives no expected_output: the text the expected failure prints";
        if (code == 0)
            return "gives expected_exit_code 0, which isn't a failure: drop expected_exit_code and expected_output for a test that should pass";
        if (code is 126 or 127)
            return $"gives expected_exit_code {code}, which means the command couldn't start: that's never the failure a test expects";
        if (code is < 0 or > 125)
            return $"gives expected_exit_code {code}, which is a signal, a timeout or out of range, not a failure the program reports";

        // Like a pass, the last run of the command decides.
        if (evidence.Last(cited) is not { } last)
            return evidence.Started.Contains(cited) ? "only started in the background (shell_run_background), which records no exit status"
                : evidence.Lines.Contains(cited) ? "ran inside a longer script or command, whose lines have no exit status of their own"
                : "never ran this run";
        if (last.ExitCode == code && FailureOutput(last.Output).Contains(r.ExpectedOutput, StringComparison.Ordinal))
            return ShellExitStatus.Classify(last.Command) is { Kind: not ShellVerdictKind.Safe } verdict
                ? $"failed as expected, but its exit status isn't only the program's: {verdict.Reason}"
                : null;
        var lastOnly = evidence.Runs.Count(e => CommandIdentity.Key(e.Command) == cited) > 1 ? " on its last run" : "";
        return last.ExitCode switch
        {
            0 => $"exited 0{lastOnly}: the failure it tests didn't happen",
            { } c when c == code => $"exited {code}{lastOnly}, but its output doesn't contain \"{r.ExpectedOutput}\" (the first and last {OutputExcerpt.Half} characters are kept), so it may have failed for another reason",
            { } c => $"exited {c}{lastOnly}, not {code}" + (c is 126 or 127 ? ": the command couldn't start" : c > 128 ? ": it was killed by a signal" : ""),
            null => $"never finished with an exit code{lastOnly} (denied or timed out)",
        };
    }

    // The output a failing run recorded, without the "[EXIT n]" line the shell tool puts first.
    private static string FailureOutput(string? output) =>
        output is null ? ""
        : !output.StartsWith("[EXIT ", StringComparison.Ordinal) ? output
        : output.IndexOf('\n') is var nl and > 0 ? output[(nl + 1)..] : "";

    // TestReport message helpers

    // Reads acceptance_criteria from brief.json (best-effort; returns empty on any error).
    private async Task<List<string>> TryReadAcceptanceCriteriaAsync(CancellationToken ct)
    {
        var briefPath = Expand(_validationConfig?.BriefPath ?? FuseraftPaths.LocalBrief);
        if (!File.Exists(briefPath)) return [];

        try
        {
            var raw = AgentJson.Repair(await File.ReadAllTextAsync(briefPath, ct));
            using var doc = JsonDocument.Parse(raw);

            // Accept both camelCase and PascalCase property names.
            if (!doc.RootElement.TryGetProperty("acceptance_criteria", out var arr) &&
                !doc.RootElement.TryGetProperty("AcceptanceCriteria", out arr))
                return [];

            return arr.EnumerateArray()
                .Where(el => el.ValueKind == JsonValueKind.String)
                .Select(el => el.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
        }
        catch { return []; }
    }

    private static string BuildTestReportTemplate(string reportPath) =>
        $"\n  write_file(\"{reportPath}\",\n" +
        "  {\n" +
        "    \"results\": [\n" +
        "      {\n" +
        "        \"criterion\": \"<exact text from brief.json acceptance_criteria>\",\n" +
        "        \"status\": \"PASS\",\n" +
        "        \"command\": \"<exact shell command you ran to verify it>\",\n" +
        "        \"exit_code\": 0\n" +
        "      }\n" +
        "    ],\n" +
        "    \"fake_test_files\": []\n" +
        "  })";

    private static string FormatCriteriaHint(List<string> criteria, string countNote)
    {
        if (criteria.Count == 0) return string.Empty;
        return $"\n\nbrief.json acceptance_criteria ({criteria.Count} — {countNote}):\n" +
               string.Join("\n", criteria.Select((c, i) => $"  {i + 1}. {c}"));
    }

    // RelatedTestsPass

    private async Task<(bool, string?)> EvaluateRelatedTestsPassAsync(
        string contractName,
        CancellationToken ct)
    {
        if (_testSelector is not { FindRelatedCommand.Length: > 0 })
            return (false,
                $"Contract '{contractName}' config error: RelatedTestsPass requires " +
                "TestSelector.FindRelatedCommand to be set at the orchestration level.");

        if (string.IsNullOrWhiteSpace(_testSelector.FullSuiteCommand))
            return (false,
                $"Contract '{contractName}' config error: RelatedTestsPass requires " +
                "TestSelector.FullSuiteCommand so it has a test runner command to execute.");

        // Resolve changed files for the current session.
        var changedFiles = await LoadChangedFilesAsync(ct);

        // Discover related test targets for each changed file. File names and targets are agent-controlled, so
        // each reaches the shell quoted as one word; one that can't be quoted safely runs the full suite instead.
        var targets  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unsafeArg = false;
        foreach (var file in changedFiles)
        {
            if (QuoteShellArg(file) is not { } quotedFile) { unsafeArg = true; break; }
            var cmd    = _testSelector.FindRelatedCommand.Replace("{file}", quotedFile, StringComparison.Ordinal);
            var result = await RunShellAsync(cmd, ct);
            if (!result.Succeeded) continue;
            foreach (var line in result.Stdout.Split('\n'))
            {
                var t = line.Trim();
                if (t.Length > 0) targets.Add(t);
            }
        }

        var quotedTargets = targets.Select(QuoteShellArg).ToList();
        string testCommand = !unsafeArg && quotedTargets.Count > 0 && quotedTargets.All(t => t is not null)
            ? _testSelector.FullSuiteCommand.TrimEnd() + " " + string.Join(" ", quotedTargets)
            : _testSelector.FullSuiteCommand;

        var testResult = await RunShellAsync(testCommand, ct);

        if (!testResult.Succeeded)
        {
            var combined = string.Join("\n", new[] { testResult.Stdout, testResult.Stderr }
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.TrimEnd()));
            const int cap = 2_000;
            if (combined.Length > cap) combined = combined[..cap] + "\n[output truncated]";

            return (false,
                $"Contract '{contractName}' failed — targeted tests did not pass (exit {testResult.ExitCode}).\n\n" +
                $"Command: {testCommand}\n\n{combined}");
        }

        return (true, null);
    }

    private async Task<IReadOnlyList<string>> LoadChangedFilesAsync(CancellationToken ct)
    {
        var logPath = ChangeLogPath;
        if (logPath is null || !System.IO.File.Exists(logPath)) return [];

        try
        {
            var raw = await System.IO.File.ReadAllTextAsync(logPath, ct);
            var log = JsonSerializer.Deserialize<ChangeLogDoc>(raw, JsonOpts) ?? new ChangeLogDoc();
            var sessionId = OwnSession(log);
            var entry = (sessionId is not null
                ? log.Entries.Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal))
                : (IEnumerable<ChangeEntryDoc>)log.Entries)
                .OrderByDescending(e => e.TurnIndex)
                .FirstOrDefault();
            return entry?.FilesWritten ?? [];
        }
        catch { return []; }
    }

    /// <summary>One shell word that stands for exactly <paramref name="value"/>, or null when cmd.exe can't be made to.</summary>
    internal static string? QuoteShellArg(string value)
    {
        if (value.Any(char.IsControl)) return null;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            // Inside double quotes cmd.exe takes & | < > ^ literally; % and ! still expand and " ends the quote.
            return value.IndexOfAny(['"', '%', '!']) >= 0 ? null : $"\"{value}\"";
        return "'" + value.Replace("'", "'\\''") + "'";
    }

    private async Task<ProcessResult> RunShellAsync(string command, CancellationToken ct) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            // cmd.exe re-parses its own command line, so it gets the raw string (see ShellPlugin).
            ? await ProcessHelper.RunAsync(
                "cmd.exe", $"/c {command}", workingDirectory: _sandboxRoot, timeoutSeconds: 120, cancellationToken: ct)
            // bash takes the whole command as the one argument after -c. As a raw string it was split
            // into words, and bash ran only the first: `npm test` ran `npm`.
            : await ProcessHelper.RunAsync(
                "bash", ["-c", command], workingDirectory: _sandboxRoot, timeoutSeconds: 120, cancellationToken: ct);


    // Evidence-source helpers (prefer graph, fall back to flat log)

    // Whether the run has somewhere it records what it does. A team run always has the evidence graph; an empty record
    // only means nothing has happened yet. With no record at all, a check of the run's own work has nothing to read.
    private bool EvidenceConfigured => _evidenceStore is not null || _validationConfig?.ChangeLogPath is not null;

    private static string NoEvidenceError(string contractName) =>
        $"Contract '{contractName}' failed — this run records no evidence (no evidence graph or change log is configured), " +
        "so it can't confirm what the run did. This is a fuseraft configuration error, not something to fix in the work: " +
        "report it, and hand off on a route that doesn't need this check.";

    private async Task<HashSet<string>> LoadWrittenFilesAsync(CancellationToken ct)
    {
        // Prefer evidence graph when available — it has typed FileWrite nodes.
        if (_evidenceStore is not null)
        {
            var paths = await _evidenceStore.GetWrittenFilePathsAsync(ct);
            return paths.Select(PathHelpers.NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        return await LoadWrittenFilesFromChangeLogAsync(ct);
    }

    private async Task<HashSet<string>> LoadWrittenFilesFromChangeLogAsync(CancellationToken ct)
    {
        var logPath = ChangeLogPath;
        if (logPath is null || !File.Exists(logPath))
            return [];

        try
        {
            var raw = await File.ReadAllTextAsync(logPath, ct);
            var log = JsonSerializer.Deserialize<ChangeLogDoc>(raw, JsonOpts) ?? new ChangeLogDoc();
            var sessionId = OwnSession(log);
            var entries = sessionId is not null
                ? log.Entries.Where(e => string.Equals(e.SessionId, sessionId, StringComparison.Ordinal))
                : (IEnumerable<ChangeEntryDoc>)log.Entries;

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                foreach (var p in entry.FilesWritten)
                    if (!string.IsNullOrWhiteSpace(p))
                        paths.Add(PathHelpers.NormalizePath(p));
            return paths;
        }
        catch { return []; }
    }

    // The graph when there is one, else the change log; either way only this session's saved turns and branches, with
    // the file changes recorded alongside them, so a run's freshness is read from the same place as the run.
    private async Task<CommandEvidence> LoadCommandEvidenceAsync(CancellationToken ct)
    {
        var root = WorkRoot;
        if (_evidenceStore is not null)
        {
            var nodes = await _evidenceStore.QueryNodes(n =>
                n.NodeType is "CommandRun" or "CommandStarted" ? !string.IsNullOrWhiteSpace(n.Command)
                : n.NodeType is "FileWrite" or "FileDelete" or ChangeTracker.StoppedTryChange or ChangeTracker.ChangedOutsideNode && n.Seq is not null, ct);
            return new(
                nodes.Where(n => n.NodeType is "CommandRun" or "CommandStarted").Select(n => n.NodeType == "CommandStarted"
                    ? new CommandExecution(n.Command!, null, null, Started: true, n.Seq)
                    : new CommandExecution(n.Command!, n.ExitCode, n.Output, Started: false, n.Seq, n.Inputs)),
                new EvidenceFreshness(nodes.Where(n => n.Path is not null && n.NodeType is not ("CommandRun" or "CommandStarted"))
                    .Select(n => new FileChangeEvent(n.Path!, n.Seq!.Value, n.PriorHash,
                        n.NodeType == "FileDelete" ? FileStateRecord.Absent : n.ContentHash)), root));
        }

        var logPath = ChangeLogPath;
        if (logPath is null || !File.Exists(logPath)) return new([]);
        try
        {
            var log = JsonSerializer.Deserialize<ChangeLog>(await File.ReadAllTextAsync(logPath, ct), JsonOpts) ?? new ChangeLog();
            var own = string.IsNullOrEmpty(_sessionId) ? null : _sessionId;
            return new(CommandEvidence.FromChangeLog(log, own), new EvidenceFreshness(EvidenceFreshness.FromChangeLog(log, own), root));
        }
        catch { return new([]); }
    }

    private string WorkRoot => _validationConfig?.WorkRoot ?? Directory.GetCurrentDirectory();

    // This run's change log: its own session's file when the path names one.
    private string? ChangeLogPath => _validationConfig?.ChangeLogPath is { } p ? Expand(p) : null;

    // The engine's own session; the file's stamp only when the engine has none (tests), since another run may have stamped it.
    private string? OwnSession(ChangeLogDoc log) => string.IsNullOrEmpty(_sessionId) ? log.ActiveSessionId : _sessionId;

    // What a passing command depends on: its dependsOn globs, or every file but the team's artifacts and fuseraft's own.
    private VerificationScope ScopeOf(ContractPredicate pred) =>
        VerificationScope.For(pred.DependsOn?.Select(Expand), VerificationScope.ExcludedFiles(_validationConfig, Expand), WorkRoot);


    // A `|` on its own (not half of `||`) separates a literal pattern's alternatives.
    private static readonly System.Text.RegularExpressions.Regex AlternativeSeparator = new(@"(?<!\|)\|(?!\|)");

    // Local DTOs (avoid coupling to the full ChangeLog model)

    private sealed record ChangeLogDoc
    {
        [JsonPropertyName("activeSessionId")]
        public string? ActiveSessionId { get; init; }

        [JsonPropertyName("entries")]
        public List<ChangeEntryDoc> Entries { get; init; } = [];
    }

    private sealed record ChangeEntryDoc
    {
        [JsonPropertyName("sessionId")]
        public string? SessionId { get; init; }

        [JsonPropertyName("turnIndex")]
        public int TurnIndex { get; init; }

        [JsonPropertyName("filesWritten")]
        public List<string> FilesWritten { get; init; } = [];

        [JsonPropertyName("commandsRun")]
        public List<CommandDoc> CommandsRun { get; init; } = [];

        [JsonPropertyName("commandsStarted")]
        public List<string>? CommandsStarted { get; init; }
    }

    private sealed record CommandDoc
    {
        [JsonPropertyName("command")]
        public string? Command { get; init; }

        [JsonPropertyName("succeeded")]
        public bool Succeeded { get; init; }

        public int? ExitCode { get; init; }

        public string? Output { get; init; }
    }

    private sealed record TestReportDoc
    {
        [JsonPropertyName("results")]
        public List<TestResultDoc>? Results { get; init; }
    }

    private sealed record TestResultDoc
    {
        [JsonPropertyName("criterion")]
        public string? Criterion { get; init; }

        [JsonPropertyName("status")]
        public string? Status { get; init; }

        [JsonPropertyName("command")]
        public string? Command { get; init; }

        [JsonPropertyName("evidence")]
        public string? Evidence { get; init; }

        [JsonPropertyName("expected_exit_code")]
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public int? ExpectedExitCode { get; init; }

        [JsonPropertyName("expected_output")]
        public string? ExpectedOutput { get; init; }
    }

    // Detects double-serialized JSON — where an agent wrote a JSON object as a JSON string
    // (i.e., the file content is "\"{ ... }\"" instead of "{ ... }"). Unwraps the string
    // and returns the inner JSON so downstream parse code can work correctly.
    internal static string TryUnwrapDoubleSerializedJson(string raw)
    {
        raw = AgentJson.Repair(raw);
        var trimmed = raw.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '"') return raw;
        try
        {
            var inner = JsonSerializer.Deserialize<string>(trimmed);
            if (inner is not null)
            {
                var innerTrimmed = inner.AsSpan().TrimStart();
                if (innerTrimmed.Length > 0 && (innerTrimmed[0] == '{' || innerTrimmed[0] == '['))
                    return inner;
            }
        }
        catch { /* fall through */ }
        return raw;
    }
}
