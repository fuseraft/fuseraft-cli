using System.Text.Json.Nodes;
using fuseraft.Cli.Team;
using fuseraft.Infrastructure.Plugins;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuseraftCli.Tests;

/// <summary>Team format version 1 is frozen: everything it accepted at the freeze must keep loading.</summary>
public sealed class TeamFormatV1Tests
{
    private static string Frozen(params string[] parts) =>
        Path.Combine([BuiltinTemplatesTests.RepoRoot(), "tests", "FuseraftCli.Tests", "TeamFormat", "v1", .. parts]);

    // The gates and options version 1 shipped with. Never remove an entry: add new gates to TeamChecks only.
    private static readonly Dictionary<string, string[]> V1Gates = new()
    {
        ["fileExists"]               = [],
        ["filesWritten"]             = [],
        ["checklistComplete"]        = [],
        ["commandSucceeded"]         = ["fallback"],
        ["testReport"]               = ["noFailures", "hasAssertions"],
        ["relatedTestsPass"]         = [],
        ["anyFileWritten"]           = ["fallback"],
        ["reviewJudgement"]          = [],
        ["acceptanceCriteriaPassed"] = [],
        ["sessionContextWritten"]    = [],
        ["noRepeatedShellFailures"]  = [],
    };

    // The built-in tool groups version 1 shipped with.
    private static readonly string[] V1ToolGroups =
    [
        "Changes", "Chatroom", "CodeExecution", "Compaction", "Document", "FileSystem", "Git", "Handoff", "Http",
        "Json", "Objective", "Probe", "Scratchpad", "Search", "SessionContext", "Shell", "Subagent",
    ];

    public static TheoryData<string> FrozenTeams()
    {
        var data = new TheoryData<string> { Path.Combine("kitchen-sink", "team.yaml") };
        foreach (var f in Directory.GetFiles(Frozen("examples"), "*.yaml").Order())
            data.Add(Path.Combine("examples", Path.GetFileName(f)));
        return data;
    }

    [Theory]
    [MemberData(nameof(FrozenTeams))]
    public void FrozenTeam_StillLoadsAndCompiles(string file) =>
        Assert.NotEmpty(TeamConfigLoader.LoadAndCompile(Frozen(file)).Agents);

    [Fact]
    public void Schema_StillAcceptsEverythingV1Did()
    {
        var frozen  = (JsonObject)JsonNode.Parse(File.ReadAllText(Frozen("team.schema.json")))!;
        var current = TeamSchema.Build();
        var problems = new List<string>();
        Compare(frozen, current, frozen, current, "", problems, []);
        Assert.Empty(problems);
    }

    [Fact]
    public void V1Gates_KeepTheirNamesAndOptions()
    {
        foreach (var (gate, options) in V1Gates)
        {
            Assert.True(TeamChecks.IsCheck(gate), $"gate '{gate}' was removed");
            foreach (var option in options)
                Assert.Contains(option, TeamChecks.OptionsOf(TeamChecks.Canonical(gate)), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void OnlyV1Gates_AreReservedFromArtifactNames()
    {
        foreach (var gate in TeamChecks.Names)
            Assert.Equal(V1Gates.ContainsKey(gate), TeamChecks.IsReserved(gate));
    }

    [Fact]
    public void V1ToolGroups_AreStillRegistered()
    {
        using var registry = new PluginRegistry(NullLoggerFactory.Instance).RegisterDefaults();
        foreach (var group in V1ToolGroups)
            Assert.Contains(group, registry.RegisteredPlugins, StringComparer.OrdinalIgnoreCase);
    }

    // The current schema must accept every document the frozen one did: nothing removed, nothing newly
    // required, no type, enum or limit narrowed.
    private static void Compare(JsonNode? was, JsonNode? now, JsonObject wasRoot, JsonObject nowRoot, string at,
        List<string> problems, HashSet<string> seen)
    {
        if (was is not JsonObject w) return;
        if (now is not JsonObject n) { problems.Add($"{at}: no longer a schema object"); return; }

        if (w["$ref"]?.GetValue<string>() is { } wasRef)
        {
            if (!seen.Add($"{wasRef}|{n["$ref"]}")) return;
            Compare(Resolve(wasRoot, wasRef), n["$ref"] is { } nowRef ? Resolve(nowRoot, nowRef.GetValue<string>()) : n,
                wasRoot, nowRoot, at, problems, seen);
            return;
        }
        if (n["$ref"]?.GetValue<string>() is { } onlyNowRef)
        {
            Compare(w, Resolve(nowRoot, onlyNowRef), wasRoot, nowRoot, at, problems, seen);
            return;
        }

        if (Strings(w["type"]) is { } wasTypes)
            foreach (var t in wasTypes.Except(Strings(n["type"]) ?? wasTypes))
                problems.Add($"{at}: no longer accepts type {t}");

        if (w["enum"] is JsonArray wasEnum)
        {
            var nowEnum = (n["enum"] as JsonArray)?.Select(v => v?.ToJsonString()).ToHashSet();
            foreach (var v in wasEnum.Select(v => v?.ToJsonString()))
                if (nowEnum is not null && !nowEnum.Contains(v))
                    problems.Add($"{at}: no longer accepts {v}");
        }

        foreach (var key in new[] { "minimum", "maximum", "minItems", "maxItems", "pattern", "const" })
            if (n[key] is { } limit && (w[key] is null || w[key]!.ToJsonString() != limit.ToJsonString()))
                problems.Add($"{at}: {key} changed to {limit.ToJsonString()}");

        foreach (var name in (Strings(n["required"]) ?? []).Except(Strings(w["required"]) ?? []))
            problems.Add($"{at}: '{name}' is newly required");

        if (n["additionalProperties"] is JsonValue nowExtra && !nowExtra.GetValue<bool>()
            && w["additionalProperties"] is not JsonValue)
            problems.Add($"{at}: no longer accepts additional fields");

        if (w["properties"] is JsonObject wasProps)
            foreach (var (name, schema) in wasProps)
            {
                var nowProps = n["properties"] as JsonObject;
                if (nowProps?[name] is { } nowProp) Compare(schema, nowProp, wasRoot, nowRoot, $"{at}/{name}", problems, seen);
                else if (n["additionalProperties"] is not JsonObject) problems.Add($"{at}/{name}: removed");
            }

        foreach (var key in new[] { "items", "additionalProperties" })
            if (w[key] is JsonObject && n[key] is not null) Compare(w[key], n[key], wasRoot, nowRoot, $"{at}/{key}", problems, seen);

        foreach (var key in new[] { "anyOf", "oneOf" })
            if (w[key] is JsonArray wasAlts)
            {
                var nowAlts = n[key] as JsonArray;
                if (nowAlts is null || nowAlts.Count < wasAlts.Count) { problems.Add($"{at}/{key}: alternatives removed"); continue; }
                for (var i = 0; i < wasAlts.Count; i++)
                    Compare(wasAlts[i], nowAlts[i], wasRoot, nowRoot, $"{at}/{key}[{i}]", problems, seen);
            }
    }

    private static List<string>? Strings(JsonNode? node) => node switch
    {
        JsonValue v  => [v.GetValue<string>()],
        JsonArray a  => [.. a.Select(x => x!.GetValue<string>())],
        _            => null,
    };

    private static JsonNode? Resolve(JsonObject root, string pointer)
    {
        JsonNode? node = root;
        foreach (var part in pointer.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
            node = node?[part];
        return node;
    }
}
