using System.Text.Json;
using fuseraft.Core;
using fuseraft.Core.Bots;
using fuseraft.Core.Models;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Team;
using fuseraft.Orchestration;
using fuseraft.Orchestration.Contracts;

namespace fuseraft.Cli.Team;

/// <summary>Tracks facts several checks must agree on while a team compiles.</summary>
internal sealed class TeamCompileState
{
    public string? BriefPath { get; private set; }
    public string? BriefName { get; private set; }
    public string? TestReportPath { get; private set; }
    public bool UsesTestSelector { get; private set; }
    private string? _testSelectorAt;

    public void NoteBrief(string name, string path, string at)
    {
        if (BriefName is not null && BriefName != name)
            throw new TeamConfigException($"{at}: brief checks already use '{BriefName}'; only one brief artifact is supported per team.");
        BriefPath = path;
        BriefName = name;
    }

    public void NoteTestReport(string path, string at)
    {
        if (TestReportPath is not null && !TestReportPath.Equals(path, StringComparison.Ordinal))
            throw new TeamConfigException($"{at}: only one test report artifact is supported; '{TestReportPath}' is already used.");
        TestReportPath = path;
    }

    public void NeedsTestSelector(string at)
    {
        UsesTestSelector = true;
        _testSelectorAt ??= at;
    }

    public string? TestSelectorAt => _testSelectorAt;
}

/// <summary>Compiles a v2 <see cref="TeamConfig"/> into the runtime <see cref="OrchestrationConfig"/>.</summary>
public static class TeamCompiler
{
    /// <summary>The state name an edge to <c>end</c> targets.</summary>
    public const string EndState = "end";

    // A header the CLI owns, or one that would break the request, is a load error rather than a surprise at the first call.
    private static void CheckHeaders(ModelConfig model, string at)
    {
        foreach (var (name, value) in model.Headers ?? [])
            if (fuseraft.Infrastructure.ModelHeaders.Check(name, value, allowVariables: true) is { } error)
                throw new TeamConfigException($"{at}.headers: {error}");
        for (var i = 0; i < (model.FalloverModels?.Count ?? 0); i++)
            CheckHeaders(model.FalloverModels![i], $"{at}.falloverModels[{i}]");
    }

    private static readonly Dictionary<string, (string Shape, string Anchor)> RemovedPatterns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mapreduce"]     = ("an edge with each (to: Mapper, each: plan.items, join: Reducer)", "map-reduce"),
        ["magentic"]      = ("a manager agent with a route to each worker and each worker's route back", "a-manager-and-workers"),
        ["adversarial"]   = ("a generator and a critic that routes back with maxRevisits", "generate-and-critique"),
        ["scattergather"] = ("a parallel edge (to: [A, B, C]) with a join agent", "parallel-experts"),
    };

    // The fuseraft tools an acpAgent may call through the protocol: fs/* through FileSystem, terminal/* through Shell.
    private static readonly HashSet<string> AcpTools = new(StringComparer.OrdinalIgnoreCase) { "FileSystem", "Shell" };

    private static readonly Dictionary<string, string> RemovedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Decision"] = "record decisions in a file the team declares as an artifact, and list it under 'reads:' for the agents that need it.",
        ["Graph"]    = "use the Search tools (search_content, search_symbol) to find references.",
    };

    internal static readonly HashSet<string> AdvancedTopLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        "systemPrompt", "systemPromptPath", "warnTurnTokens", "contextBudget", "compaction", "scratchpad",
        "chatroom", "telemetry", "checkpoint", "apiProfiles", "verifier", "failureHandling",
        "brownfield", "testSelector", "skillCuration", "memory", "output",
    };

    internal static readonly HashSet<string> AdvancedAgent = new(StringComparer.OrdinalIgnoreCase)
    {
        "functionChoice", "trustScore", "contextWindow", "context", "skipExecutionState", "capabilities",
        "maxToolCallsPerTurn", "maxInTurnContextTokens", "maxInTurnToolPairs", "deferTools",
        "subagentModel", "subagentPlugins", "subagentMaxToolCalls",
    };

    /// <summary>Compiles <paramref name="team"/>; throws <see cref="TeamConfigException"/> naming the first problem.</summary>
    public static OrchestrationConfig Compile(TeamConfig team)
    {
        if (string.IsNullOrWhiteSpace(team.Team))
            throw new TeamConfigException("team: give the team a name, e.g. 'team: DevTeam'.");
        if (team.Agents.Count == 0)
            throw new TeamConfigException("agents: declare at least one agent.");
        foreach (var server in team.McpServers ?? [])
            if (server.LimitProblem() is { } limitProblem)
                throw new TeamConfigException($"mcpServers: {limitProblem}");
        foreach (var name in team.Agents.Keys)
            if (name.Equals(EndState, StringComparison.OrdinalIgnoreCase))
                throw new TeamConfigException("agents.end: 'end' is reserved for the edge that finishes a run; rename the agent.");
        foreach (var (name, artifact) in team.Artifacts)
        {
            if (string.IsNullOrWhiteSpace(artifact.Path))
                throw new TeamConfigException($"artifacts.{name}: path is required.");
            if (TeamChecks.IsReserved(name))
                throw new TeamConfigException($"artifacts.{name}: '{name}' is also a check name, so 'requires: [{name}]' would be ambiguous; rename the artifact (e.g. '{name}File').");
            if (artifact.Shape is { } shape && ArtifactShape.Describe(shape, $"artifacts.{name}.shape") is { } shapeError)
                throw new TeamConfigException(shapeError);
        }

        var state  = new TeamCompileState();
        var advanced = ReadAdvanced(team.Advanced);
        var flow   = CompileFlow(team, state);

        if (state.UsesTestSelector && advanced.TestSelector is null)
            throw new TeamConfigException($"{state.TestSelectorAt}: relatedTestsPass needs advanced.testSelector (findRelatedCommand and fullSuiteCommand).");

        var agents = team.Agents.Select(kv => CompileAgent(kv.Key, kv.Value, team, flow)).ToList();

        if (advanced.Verifier is { AgentName: { Length: > 0 } verifierName } && !team.Agents.ContainsKey(verifierName))
            throw new TeamConfigException($"advanced.verifier.agentName: '{verifierName}' isn't declared under agents.");

        foreach (var (name, m) in team.Models) CheckHeaders(m, $"models.{name}");

        var validation = new ValidationConfig();
        validation = validation with
        {
            BriefPath      = state.BriefPath ?? (team.Artifacts.TryGetValue("brief", out var b) ? b.Path : validation.BriefPath),
            TestReportPath = state.TestReportPath ?? (team.Artifacts.TryGetValue("testResults", out var tr) ? tr.Path : validation.TestReportPath),
            ArtifactPaths  = [.. team.Artifacts.Values.Select(a => a.Path)],
        };

        return advanced with
        {
            Name           = team.Team,
            Description    = team.Description,
            Models         = team.Models,
            Agents         = agents,
            Selection      = flow.Selection,
            MaxTurns       = (team.Limits ?? new()).MaxTurns,
            MaxTotalTokens = team.Limits?.MaxTokens,
            Security       = team.Security ?? new SecurityConfig(),
            McpServers     = team.McpServers ?? [],
            Contracts      = flow.Contracts,
            Validation     = validation,
            ChangeTracking = new ChangeTrackingConfig(),
            EvidenceStore  = new EvidenceStoreConfig(),
            Events         = new EventsConfig(),
            Checkpoint     = advanced.Checkpoint ?? new CheckpointConfig(),
        };
    }

    private sealed record CompiledFlow(
        SelectionStrategyConfig Selection,
        List<ContractConfig> Contracts,
        Dictionary<string, List<(HandoffRoute Route, List<CompiledCheck> Gates)>> Routes,
        HashSet<string> FlowAgents,
        Dictionary<string, (string Pass, string Fail)> CheckRoutes);

    private static CompiledFlow CompileFlow(TeamConfig team, TeamCompileState state)
    {
        if (team.Flow.ValueKind != JsonValueKind.Object)
            throw new TeamConfigException("flow: required. Use 'start' + 'steps'.");

        var props = team.Flow.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        return props.TryGetValue("Pattern", out var pattern) ? RemovedPattern(pattern) : CompileSteps(team, props, state);
    }

    private static CompiledFlow RemovedPattern(JsonElement value)
    {
        var pattern = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        if (RemovedPatterns.TryGetValue(pattern, out var removed))
            throw new TeamConfigException(
                $"flow.pattern: '{pattern}' is no longer a pattern. Write it as steps: {removed.Shape}. " +
                $"See https://fuseraft.ai/fuseraft-cli/strategies/#{removed.Anchor}");
        throw new TeamConfigException("flow.pattern: flows are written as start + steps; there are no patterns.");
    }

    private static CompiledFlow CompileSteps(TeamConfig team, Dictionary<string, JsonElement> props, TeamCompileState state)
    {
        foreach (var key in props.Keys)
            if (!key.Equals("Start", StringComparison.OrdinalIgnoreCase) && !key.Equals("Steps", StringComparison.OrdinalIgnoreCase))
                throw new TeamConfigException($"flow: unknown field '{key}'. A flow takes start and steps.");

        var start = props.TryGetValue("Start", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : null;
        if (start is null) throw new TeamConfigException("flow.start: name the agent that runs first.");
        if (!team.Agents.ContainsKey(start)) throw new TeamConfigException($"flow.start: '{start}' isn't declared under agents.");

        if (!props.TryGetValue("Steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Object)
            throw new TeamConfigException("flow.steps: list each agent's outgoing edges, e.g. 'Planner: [{ to: Developer }]'.");

        var states    = new Dictionary<string, StateConfig>(StringComparer.Ordinal);
        var contracts = new List<ContractConfig>();
        var routes    = new Dictionary<string, List<(HandoffRoute, List<CompiledCheck>)>>(StringComparer.Ordinal);
        var targets   = new List<(string Target, string At)>();
        var branchOnly = new HashSet<string>(StringComparer.Ordinal);
        var usesEnd   = false;
        var endEdges  = new List<(string At, IReadOnlyList<string> Gates)>();
        var checkRoutes = new Dictionary<string, (string Pass, string Fail)>(StringComparer.Ordinal);

        foreach (var step in stepsEl.EnumerateObject())
        {
            var stepAt = $"flow.steps.{step.Name}";
            if (!team.Agents.ContainsKey(step.Name))
                throw new TeamConfigException($"{stepAt}: a step is named after the agent that runs it, and '{step.Name}' isn't declared under agents.");
            if (step.Value.ValueKind != JsonValueKind.Array)
                throw new TeamConfigException($"{stepAt}: expected a list of edges, e.g. '- to: Tester'.");

            var transitions = new List<TransitionConfig>();
            var stepRoutes  = new List<(HandoffRoute, List<CompiledCheck>)>();
            var signals     = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var isCheck     = team.Agents[step.Name].Check is not null;
            string? passRoute = null, failRoute = null;
            var i = 0;

            foreach (var edgeEl in step.Value.EnumerateArray())
            {
                var at = $"{stepAt}[{i++}]";
                var edge = ReadEdge(edgeEl, at);

                var fanOut = edge.Each is not null;
                if (fanOut && (edge.To.Count != 1 || edge.To[0].Equals(EndState, StringComparison.OrdinalIgnoreCase)))
                    throw new TeamConfigException($"{at}: an edge with each runs one agent once per item; to names that agent, e.g. 'to: Mapper'.");
                if (fanOut && edge.Join is null)
                    throw new TeamConfigException($"{at}: an edge with each runs {edge.To[0]} once per item in parallel and needs 'join:' naming the agent that runs after them.");
                if (!fanOut && edge.MaxConcurrency is not null)
                    throw new TeamConfigException($"{at}: maxConcurrency only applies to an edge with each.");
                if (edge.MaxConcurrency is < 0)
                    throw new TeamConfigException($"{at}.maxConcurrency: must be 0 (unlimited) or more.");

                var parallel = edge.To.Count > 1 || fanOut;
                if (parallel && edge.Join is null)
                    throw new TeamConfigException($"{at}: an edge to several agents runs them in parallel and needs 'join:' naming the agent that runs after them.");
                if (!parallel && edge.Join is not null)
                    throw new TeamConfigException($"{at}: join only applies when to lists several agents or the edge has each.");
                if (!parallel && edge.Merge is not null)
                    throw new TeamConfigException($"{at}: merge only applies when to lists several agents or the edge has each.");
                var each = fanOut ? CompileEach(edge.Each!, edge.MaxConcurrency ?? DefaultFanOutConcurrency, team, $"{at}.each") : null;
                if (edge.Merge is { Strategy: MergeStrategy.Ranked or MergeStrategy.SemanticDiff } m
                    && (m.Agent is null || !team.Agents.ContainsKey(m.Agent)))
                    throw new TeamConfigException($"{at}.merge: strategy {m.Strategy} needs agent, naming a declared agent that ranks or reconciles the branches.");

                foreach (var t in edge.To)
                {
                    if (t.Equals(EndState, StringComparison.OrdinalIgnoreCase))
                    {
                        if (parallel) throw new TeamConfigException($"{at}: 'end' can't be a parallel branch.");
                        usesEnd = true;
                        continue;
                    }
                    if (!team.Agents.ContainsKey(t))
                        throw new TeamConfigException($"{at}: to '{t}' isn't declared under agents.");
                    if (parallel) branchOnly.Add(t);
                    else targets.Add((t, at));
                }
                if (edge.Join is { } join)
                {
                    if (!team.Agents.ContainsKey(join))
                        throw new TeamConfigException($"{at}: join '{join}' isn't declared under agents.");
                    targets.Add((join, at));
                }
                if (edge.OnStuck is { } stuck && !stuck.Equals("abort", StringComparison.OrdinalIgnoreCase) && !team.Agents.ContainsKey(stuck))
                    throw new TeamConfigException($"{at}: onStuck '{stuck}' isn't an agent; name an agent or 'abort'.");

                var isEnd  = !parallel && edge.To[0].Equals(EndState, StringComparison.OrdinalIgnoreCase);
                if (isEnd) endEdges.Add((at, [.. edge.Requires.Select(r => GateLabel(r, team.Artifacts))]));
                var signal = edge.Name ?? (parallel ? string.Join("+", edge.To) : isEnd ? EndState : edge.To[0]);
                if (!signals.Add(signal))
                    throw new TeamConfigException($"{at}: '{step.Name}' already has an edge named '{signal}'; give one of them a name.");
                if (isCheck)
                {
                    // A check has no model to pick a route, so its exit code does: one edge for each outcome.
                    if (parallel)
                        throw new TeamConfigException($"{at}: a check step's edge goes to one agent or end; run agents in parallel from the next step.");
                    switch (edge.When?.Trim().ToLowerInvariant())
                    {
                        case "passed" when passRoute is null: passRoute = signal; break;
                        case "failed" when failRoute is null: failRoute = signal; break;
                        case "passed" or "failed":
                            throw new TeamConfigException($"{at}: '{step.Name}' already has an edge for when: {edge.When!.Trim().ToLowerInvariant()}; a check step has one edge for each outcome.");
                        default:
                            throw new TeamConfigException($"{at}.when: a check step's edges are chosen by its exit code, so when is 'passed' (exit 0) or 'failed'.");
                    }
                }

                string? contractName = null;
                var gateText = new List<CompiledCheck>();
                if (edge.Requires.Count > 0 || each is not null)
                {
                    var predicates = new List<ContractPredicate>();
                    var j = 0;
                    foreach (var req in edge.Requires)
                    {
                        var compiled = TeamChecks.Compile(req, team, $"{at}.requires[{j++}]", state);
                        predicates.AddRange(compiled.Predicates);
                        gateText.Add(compiled);
                    }
                    if (each is not null)
                    {
                        var artifact = JsonSerializer.SerializeToElement(edge.Each!.Split('.')[0]);
                        var compiled = TeamChecks.Compile(artifact, team, $"{at}.each", state);
                        predicates.AddRange(compiled.Predicates);
                        predicates.Add(new() { Type = "Shape", Path = each.Path, Shape = ListShape(each.Field) });
                        gateText.Add(compiled);
                        gateText.Add(new CompiledCheck([], $"`{edge.Each}` is a list (one {edge.To[0]} runs per item)"));
                    }
                    // Named after its gates, so diagrams and failure messages say what is checked.
                    contractName = string.Join(" + ", edge.Requires.Select(r => GateLabel(r, team.Artifacts)).Append(each is null ? null : $"each {edge.Each}").OfType<string>());
                    if (contracts.Any(c => c.Name == contractName))
                        contractName += $" ({step.Name} → {signal})";
                    contracts.Add(new ContractConfig { Name = contractName, Requires = predicates });
                }

                transitions.Add(new TransitionConfig
                {
                    To            = parallel ? edge.Join! : isEnd ? EndState : edge.To[0],
                    Targets       = parallel ? edge.To : null,
                    Parallel      = parallel,
                    Each          = each,
                    Merge         = edge.Merge,
                    Signal        = signal,
                    Contract      = contractName,
                    RecoveryAgent = edge.OnStuck is { } r && !r.Equals("abort", StringComparison.OrdinalIgnoreCase) ? r : null,
                    MaxRevisits   = edge.MaxRevisits,
                    RequireHumanApproval = edge.Approve,
                    // Escalation after MaxRevisits quotes the reviewing agent's own output.
                    ReviewArtifactPath = edge.MaxRevisits > 0 && team.Agents[step.Name].Writes.FirstOrDefault() is { } reviewArt
                        ? team.Artifacts[reviewArt].Path
                        : null,
                });

                var verb = isEnd ? "finish the run"
                    : fanOut ? $"run {edge.To[0]} once for each item of {edge.Each}, in parallel, then {edge.Join}"
                    : parallel ? $"run {string.Join(" and ", edge.To)} in parallel, then {edge.Join}"
                    : $"hand off to {edge.To[0]}";
                var description = edge.When is { } w ? $"{verb} when {w}." : $"{verb}.";
                if (edge.Approve) description += " A person approves this handoff after the checks pass.";
                stepRoutes.Add((new HandoffRoute(signal, description), gateText));
            }

            if (transitions.Count == 0)
                throw new TeamConfigException($"{stepAt}: needs at least one edge; use '- to: end' to finish the run here.");
            if (isCheck)
            {
                if (passRoute is null || failRoute is null)
                    throw new TeamConfigException(
                        $"{stepAt}: a check step needs an edge with when: passed and one with when: failed, so a failed check never ends the run as if it passed.");
                checkRoutes[step.Name] = (passRoute, failRoute);
            }

            states[step.Name] = new StateConfig { Agent = step.Name, Transitions = transitions };
            routes[step.Name] = stepRoutes;
        }

        foreach (var (target, at) in targets)
            if (!states.ContainsKey(target))
                throw new TeamConfigException($"{at}: '{target}' has no entry under flow.steps, so the run would stall there. Add its edges, e.g. '- to: end'.");
        foreach (var branch in branchOnly.Where(b => !states.ContainsKey(b)))
            states[branch] = new StateConfig { Agent = branch, Transitions = [] };
        if (!states.ContainsKey(start))
            throw new TeamConfigException($"flow.start: '{start}' has no entry under flow.steps.");
        if (!usesEnd)
            throw new TeamConfigException("flow.steps: no edge goes to 'end', so the run can only stop at limits.maxTurns. Add '- to: end' where the work is finished.");

        OrgPolicy? policy;
        try { policy = OrgPolicy.Current(); }
        catch (InvalidOperationException ex) { throw new TeamConfigException(ex.Message); }
        if (policy?.CheckTeam(endEdges) is { } breaks) throw new TeamConfigException(breaks);

        states[EndState] = new StateConfig { Agent = string.Empty, Terminal = true };

        var selection = new SelectionStrategyConfig
        {
            Type         = OrchestratorTypes.StateMachine,
            StateMachine = new StateMachineConfig { Initial = start, States = states },
        };
        var flowAgents = new HashSet<string>(states.Values.Select(v => v.Agent).Where(a => a.Length > 0), StringComparer.Ordinal);
        return new(selection, contracts, routes, flowAgents, checkRoutes);
    }

    private static string GateLabel(JsonElement item, Dictionary<string, ArtifactConfig> artifacts) => item.ValueKind switch
    {
        JsonValueKind.String => artifacts.ContainsKey(item.GetString()!) || !TeamChecks.IsCheck(item.GetString()!)
            ? item.GetString()!
            : TeamChecks.Canonical(item.GetString()!),
        JsonValueKind.Object => item.EnumerateObject().First(p => TeamChecks.IsCheck(p.Name)) is var check
            && check.Value.ValueKind == JsonValueKind.String
                ? $"{TeamChecks.Canonical(check.Name)} {check.Value.GetString()}"
                : TeamChecks.Canonical(check.Name),
        _ => item.GetRawText(),
    };

    private const int DefaultFanOutConcurrency = 4;

    private static FanOutConfig CompileEach(string each, int maxConcurrency, TeamConfig team, string at)
    {
        var parts = each.Split('.');
        if (parts.Any(string.IsNullOrWhiteSpace))
            throw new TeamConfigException($"{at}: '{each}' isn't a list reference; write an artifact, or artifact.field for a list inside it, e.g. 'plan.items'.");
        if (!team.Artifacts.TryGetValue(parts[0], out var artifact))
            throw new TeamConfigException($"{at}: '{parts[0]}' isn't declared under artifacts. each names the artifact holding the list, e.g. 'plan.items'.");
        return new FanOutConfig
        {
            Path           = artifact.Path,
            Field          = parts.Length > 1 ? string.Join('.', parts[1..]) : null,
            Source         = each,
            MaxConcurrency = maxConcurrency,
        };
    }

    // The shape a fan-out list must have: a list at the field path, e.g. {"a":{"b":["any"]}} for "a.b".
    private static string ListShape(string? field)
    {
        var shape = "[\"any\"]";
        if (field is not null)
            foreach (var part in field.Split('.').Reverse())
                shape = $"{{{JsonSerializer.Serialize(part)}:{shape}}}";
        return shape;
    }

    private sealed record Edge(
        List<string> To, string? Name, string? When, List<JsonElement> Requires,
        string? OnStuck, string? Join, MergeConfig? Merge, int MaxRevisits, bool Approve,
        string? Each, int? MaxConcurrency);

    internal static readonly HashSet<string> EdgeFields = new(StringComparer.OrdinalIgnoreCase)
        { "to", "name", "when", "requires", "onStuck", "join", "merge", "maxRevisits", "approve", "each", "maxConcurrency" };

    private static Edge ReadEdge(JsonElement el, string at)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new TeamConfigException($"{at}: an edge is a map, e.g. '- to: Tester'.");

        var p = el.EnumerateObject().ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var key in p.Keys)
            if (!EdgeFields.Contains(key))
                throw new TeamConfigException($"{at}: unknown field '{key}'. Edges take {string.Join(", ", EdgeFields)}.");

        string? Str(string k) => p.TryGetValue(k, out var v) && v.ValueKind != JsonValueKind.Null
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : throw new TeamConfigException($"{at}.{k}: expected text.")
            : null;

        if (!p.TryGetValue("To", out var toEl))
            throw new TeamConfigException($"{at}: to is required; name an agent, a list of agents, or 'end'.");
        var to = toEl.ValueKind switch
        {
            JsonValueKind.String => [toEl.GetString()!],
            JsonValueKind.Array  => toEl.EnumerateArray().Select(x => x.GetString() ?? "").ToList(),
            _ => throw new TeamConfigException($"{at}.to: expected an agent name or a list of agent names."),
        };
        if (to.Count == 0 || to.Any(string.IsNullOrWhiteSpace))
            throw new TeamConfigException($"{at}.to: agent names can't be empty.");

        var requires = p.TryGetValue("Requires", out var reqEl)
            ? reqEl.ValueKind switch
            {
                JsonValueKind.Array => reqEl.EnumerateArray().ToList(),
                JsonValueKind.Null  => [],
                _                   => [reqEl],
            }
            : [];

        var merge = p.TryGetValue("Merge", out var mergeEl) ? TeamConfigLoader.Deserialize<MergeConfig>(mergeEl, $"{at}.merge") : null;
        var maxRevisits = p.TryGetValue("MaxRevisits", out var mr) && mr.ValueKind == JsonValueKind.Number ? mr.GetInt32() : 0;
        var approve = p.TryGetValue("Approve", out var ap) && ap.ValueKind switch
        {
            JsonValueKind.True  => true,
            JsonValueKind.False => false,
            _ => throw new TeamConfigException($"{at}.approve: expected true or false."),
        };

        int? maxConcurrency = p.TryGetValue("MaxConcurrency", out var mc)
            ? mc.ValueKind == JsonValueKind.Number && mc.TryGetInt32(out var n) ? n : throw new TeamConfigException($"{at}.maxConcurrency: expected a whole number.")
            : null;

        return new(to, Str("Name"), Str("When"), requires, Str("OnStuck"), Str("Join"), merge, maxRevisits, approve,
            Str("Each"), maxConcurrency);
    }

    private static AgentConfig CompileAgent(string name, TeamAgentConfig agent, TeamConfig team, CompiledFlow flow)
    {
        var at = $"agents.{name}";

        foreach (var art in agent.Reads.Concat(agent.Writes))
            if (!team.Artifacts.ContainsKey(art))
                throw new TeamConfigException($"{at}: '{art}' in reads/writes isn't declared under artifacts.");

        if (agent.RemoteAgent is not null && (agent.Model is not null || agent.Tools.Count > 0 || agent.Advanced is not null || agent.Sees is not null))
            throw new TeamConfigException($"{at}: a remoteAgent runs on its own server, so model, tools, sees and advanced don't apply; remove them.");

        if (agent.AcpAgent is { } acp)
        {
            if (agent.RemoteAgent is not null)
                throw new TeamConfigException($"{at}: an agent is either a remoteAgent or an acpAgent, not both; keep one.");
            if (agent.Model is not null || agent.Advanced is not null)
                throw new TeamConfigException($"{at}: an acpAgent runs its own model, so model and advanced don't apply; remove them.");
            if (string.IsNullOrWhiteSpace(acp.Command))
                throw new TeamConfigException($"{at}.acpAgent.command: required; name the program to start, such as claude-agent-acp.");
            if (acp.TimeoutSeconds <= 0)
                throw new TeamConfigException($"{at}.acpAgent.timeoutSeconds: must be more than 0.");
            if (acp.Sandbox is not ("os" or "none"))
                throw new TeamConfigException($"{at}.acpAgent.sandbox: '{acp.Sandbox}' isn't one of os or none.");
            foreach (var tool in agent.Tools)
                if (!AcpTools.Contains(tool))
                    throw new TeamConfigException(
                        $"{at}.tools: '{tool}' can't be lent to an acpAgent. It uses its own tools; list FileSystem or Shell only to let it read and write files or run commands through fuseraft.");
        }

        if (agent.Check is { } check)
        {
            if (agent.RemoteAgent is not null || agent.AcpAgent is not null || agent.Model is not null || agent.Tools.Count > 0
                || agent.Reads.Count > 0 || agent.Writes.Count > 0 || agent.Sees is not null || agent.Advanced is not null
                || !string.IsNullOrWhiteSpace(agent.Instructions))
                throw new TeamConfigException(
                    $"{at}: a check runs a command instead of a model, so it takes only role and check; remove instructions, model, tools, reads, writes, sees, remoteAgent, acpAgent and advanced.");
            if (string.IsNullOrWhiteSpace(check.Run))
                throw new TeamConfigException($"{at}.check.run: required; give the command to run, such as 'dotnet test'.");
            if (check.TimeoutSeconds <= 0)
                throw new TeamConfigException($"{at}.check.timeoutSeconds: must be more than 0.");
            if (!flow.CheckRoutes.TryGetValue(name, out var outcome))
                throw new TeamConfigException($"{at}: a check runs as a step, so add it under flow.steps with a when: passed and a when: failed edge.");
            return new AgentConfig
            {
                Name        = name,
                Description = agent.Role,
                Plugins     = [],
                Check       = new CheckRun(check, outcome.Pass, outcome.Fail),
            };
        }

        foreach (var host in agent.RemoteAgent?.AllowedHosts ?? [])
            if (!Infrastructure.Agents.RemoteAgentHttpClient.IsHostEntry(host))
                throw new TeamConfigException($"{at}.remoteAgent.allowedHosts: '{host}' isn't a host name or IP address with an optional port; leave out the scheme, path and wildcards.");

        if (agent.RemoteAgent is null && string.IsNullOrWhiteSpace(agent.Instructions))
            throw new TeamConfigException($"{at}.instructions: required; say what this agent does and how.");

        var isolation = (agent.Sees ?? "handoff").ToLowerInvariant() switch
        {
            "handoff"      => AgentIsolation.Fresh,
            "conversation" => AgentIsolation.Shared,
            "fork"         => AgentIsolation.Fork,
            var other      => throw new TeamConfigException($"{at}.sees: '{other}' isn't valid. Use handoff, conversation or fork."),
        };

        var model = agent.Model switch
        {
            null => new ModelConfig(),
            { ValueKind: JsonValueKind.String } alias => new ModelConfig { ModelId = alias.GetString()! },
            { } obj => TeamConfigLoader.Deserialize<ModelConfig>(obj, $"{at}.model"),
        };
        CheckHeaders(model, $"{at}.model");

        var baseAgent = new AgentConfig();
        if (agent.Advanced is { ValueKind: JsonValueKind.Object } adv)
        {
            foreach (var p in adv.EnumerateObject())
                if (p.Name.Equals("knowledgeWeight", StringComparison.OrdinalIgnoreCase))
                    throw new TeamConfigException(
                        $"{at}.advanced.knowledgeWeight: the knowledge layer was removed, so there is nothing to weigh; delete the field. " +
                        "An agent sees its handoff and the artifacts it reads, or the conversation with 'sees: conversation'.");
                else if (!AdvancedAgent.Contains(p.Name))
                    throw new TeamConfigException(
                        $"{at}.advanced: '{p.Name}' isn't an advanced agent field" +
                        (IsOwnedAgentField(p.Name) ? $"; set it on the agent itself." : $". Fields: {string.Join(", ", AdvancedAgent)}."));
            baseAgent = TeamConfigLoader.Deserialize<AgentConfig>(adv, $"{at}.advanced");
        }

        foreach (var tool in agent.Tools)
            if (RemovedTools.TryGetValue(tool, out var instead))
                throw new TeamConfigException($"{at}.tools: '{tool}' was removed with the knowledge layer; {instead}");

        var tools = new List<string>(agent.Tools);
        var routes = flow.Routes.TryGetValue(name, out var r) ? r : null;
        if (routes is { Count: > 0 } && agent.RemoteAgent is null && agent.AcpAgent is null && baseAgent.FunctionChoice.Equals("none", StringComparison.OrdinalIgnoreCase))
            throw new TeamConfigException(
                $"{at}.advanced.functionChoice: 'none' stops {name} from calling handoff, so it could never leave its step. Remove it.");
        if (routes is { Count: > 0 } && agent.RemoteAgent is null && agent.AcpAgent is null && !tools.Contains(Infrastructure.Plugins.HandoffPlugin.PluginName, StringComparer.OrdinalIgnoreCase))
            tools.Add(Infrastructure.Plugins.HandoffPlugin.PluginName);

        var context = agent.Reads
            .Select(a => new ContextSource { Source = $"file:{team.Artifacts[a].Path}", Label = $"{a} ({team.Artifacts[a].Path})" })
            .Concat(baseAgent.Context ?? [])
            .ToList();

        // A Fresh agent re-invoked after a failed gate needs its own recent work to fix it.
        if (isolation == AgentIsolation.Fresh && flow.FlowAgents.Contains(name)
            && !context.Any(c => c.Source.StartsWith("own_history", StringComparison.OrdinalIgnoreCase)))
            context.Insert(0, new ContextSource { Source = "own_history:4" });

        return baseAgent with
        {
            Name          = name,
            Description   = agent.Role,
            Instructions  = TeamPrompt.Build(agent, team, routes),
            Model         = model,
            Plugins       = tools,
            Isolation     = isolation,
            Context       = context.Count > 0 ? context : null,
            RemoteAgent   = agent.RemoteAgent,
            AcpAgent      = agent.AcpAgent,
            ArtifactWrites = agent.AcpAgent is null ? [] : [.. agent.Writes.Select(a => team.Artifacts[a].Path)],
            HandoffRoutes = routes?.Select(x => x.Route).ToList() ?? [],
        };
    }

    private static bool IsOwnedAgentField(string field) =>
        OwnedAgentFields.Contains(field);

    private static readonly HashSet<string> OwnedAgentFields = new(StringComparer.OrdinalIgnoreCase)
        { "name", "instructions", "description", "model", "plugins", "isolation", "remoteAgent", "agentFile" };

    private static OrchestrationConfig ReadAdvanced(JsonElement? advanced)
    {
        if (advanced is not { ValueKind: JsonValueKind.Object } adv) return new OrchestrationConfig();

        foreach (var p in adv.EnumerateObject())
            if (!AdvancedTopLevel.Contains(p.Name))
                throw new TeamConfigException(
                    $"advanced: '{p.Name}' isn't an advanced field. Fields: {string.Join(", ", AdvancedTopLevel.Order())}.");

        return TeamConfigLoader.Deserialize<OrchestrationConfig>(adv, "advanced");
    }
}
