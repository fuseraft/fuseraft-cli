using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Cli.Team;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Config;
using fuseraft.Core.Models.Memory;
using fuseraft.Core.Models.Orchestration;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Context;
using fuseraft.Orchestration;

namespace fuseraft.Cli.Protocol;

// Wire records are deliberately separate from the internal types they're mapped from: renaming or
// reshaping an internal model must not change the JSON clients parse. Add fields freely; removing or
// renaming one is a breaking change (see WireProtocol.Version).

/// <summary>An orchestration session from <c>fuseraft sessions --json</c>.</summary>
public sealed record WireSession(
    string SessionId, string Task, string? WorkingDirectory, string? ConfigPath,
    DateTime StartedAt, DateTime LastUpdatedAt, bool IsComplete, int TurnCount)
{
    public static WireSession From(SessionIndexEntry e) => new(
        e.SessionId, e.Task, e.WorkingDirectory, e.ConfigPath,
        e.StartedAt, e.LastUpdatedAt, e.IsComplete, e.TurnCount);
}

/// <summary>An orchestration session with its messages, from <c>fuseraft sessions --show &lt;id&gt; --json</c>.</summary>
public sealed record WireSessionDetail(
    string SessionId, string Task, string? WorkingDirectory, string ConfigPath,
    DateTime StartedAt, DateTime LastUpdatedAt, bool IsComplete, IReadOnlyList<WireAgentMessage> Messages)
{
    /// <param name="routes">The team's route names, left out of each message's text as a run's bridge does.</param>
    public static WireSessionDetail From(SessionCheckpoint c, IReadOnlyCollection<string>? routes = null) => new(
        c.SessionId, c.Task, c.WorkingDirectory, c.ConfigPath, c.StartedAt, c.LastUpdatedAt, c.IsComplete,
        [.. c.Messages.Select(m => WireAgentMessage.From(m) with { Content = RouteLine.Hide(m.Content ?? "", routes ?? []) })]);
}

/// <summary>
/// One orchestration message — in a session's history and in <c>fuseraft run --bridge</c>'s
/// <c>agent_message</c> event. <c>Role</c> is <c>assistant</c> for an agent's turn and <c>user</c> for
/// injected text (a human redirect, or an <c>Orchestrator</c> correction).
/// </summary>
public sealed record WireAgentMessage(
    string AgentName, string Role, string Content, int TurnIndex, DateTime Timestamp,
    int? InputTokens, int? OutputTokens, bool IsCompactionSummary, IReadOnlyList<WireToolCall> ToolCalls,
    long? PromptTokens = null, long? CacheReadTokens = null, long? CacheWriteTokens = null, decimal? CostUsd = null,
    bool CostReported = false)
{
    public static WireAgentMessage From(AgentMessage m) => new(
        m.AgentName, m.Role, m.Content, m.TurnIndex, m.Timestamp,
        m.Usage?.InputTokens, m.Usage?.OutputTokens, m.IsCompactionSummary,
        [.. (m.ToolCalls ?? []).Select(t => new WireToolCall(t.Name, t.ArgsSummary, t.Succeeded))],
        m.Usage?.PromptTokens, m.Usage?.CacheReadTokens, m.Usage?.CacheWriteTokens, m.Usage?.CostUsd, m.Usage?.CostReported == true);
}

public sealed record WireToolCall(string Name, string? ArgsSummary, bool Succeeded);

/// <summary>A config file from <c>fuseraft config --list --json</c>; <c>Error</c> is set when it doesn't load.</summary>
public sealed record WireConfigSummary(
    string Path, string? Name, string? Description, IReadOnlyList<string> Agents, string? SelectionType, string? Error,
    IReadOnlyList<string> AgentFiles)
{
    public static WireConfigSummary From(string path, OrchestrationConfig c) => new(
        System.IO.Path.GetFullPath(path), c.Name, c.Description,
        [.. c.Agents.Select(a => a.Name)], c.Selection.Type, null, TeamConfigLoader.AgentFilePaths(path));

    public static WireConfigSummary Failed(string path, string error) =>
        new(System.IO.Path.GetFullPath(path), null, null, [], null, error, TeamConfigLoader.AgentFilePaths(path));
}

/// <summary>
/// The result of <c>fuseraft validate --json</c>. <c>Valid</c> is false when any issue's <c>Level</c> is
/// <c>error</c>; <c>Config</c> is null when the file didn't load far enough to summarise.
/// </summary>
public sealed record WireValidation(
    string Path, bool Valid, IReadOnlyList<WireIssue> Issues, WireConfigSummary? Config, IReadOnlyList<string> AgentFiles)
{
    public static WireValidation From(
        string path, IEnumerable<(string Level, string Message)> issues, OrchestrationConfig? config)
    {
        var list = issues.Select(i => new WireIssue(i.Level, i.Message)).ToList();
        return new(System.IO.Path.GetFullPath(path), list.All(i => i.Level != "error"), list,
            config is null ? null : WireConfigSummary.From(path, config), TeamConfigLoader.AgentFilePaths(path));
    }
}

/// <summary>A validation finding; <c>Level</c> is <c>error</c> or <c>warning</c>.</summary>
public sealed record WireIssue(string Level, string Message);

/// <summary>A team template from <c>fuseraft init --list-templates --json</c>.</summary>
public sealed record WireTemplate(
    string Key, string Label, string Description, string Source, string Location, IReadOnlyList<WireTemplateVariable> Variables)
{
    public static WireTemplate From(Templates.TeamTemplate t) => new(
        t.Name, t.Title, t.Description, t.SourceLabel, t.Location,
        [.. t.Variables.Select(v => new WireTemplateVariable(v.Name, v.Description, v.Default, v.Required))]);
}

/// <summary>A variable a template declares; set it with <c>fuseraft init --var name=value</c>.</summary>
public sealed record WireTemplateVariable(string Name, string? Description, string? Default, bool Required);

/// <summary>The files <c>fuseraft init --json</c> wrote, as absolute paths.</summary>
public sealed record WireInitResult(
    string Template, string Model, string? Endpoint, string ConfigPath, IReadOnlyList<string> AgentFiles,
    IReadOnlyDictionary<string, string?> Variables);

/// <summary>An agent with stored memories, from <c>fuseraft memory agents --json</c>.</summary>
public sealed record WireMemoryAgent(string Agent, int Count);

/// <summary>A REPL chat from <c>fuseraft sessions --repl --json</c>.</summary>
public sealed record WireReplSession(
    string SessionId, string ModelId, string Cwd, string? Title, string? AutoTitle,
    DateTime StartedAt, DateTime LastUpdatedAt, int TurnIndex, string FirstUserMessage, string? Bot = null, string Profile = "coding")
{
    internal const int MaxPreviewChars = 500;

    public static WireReplSession From(ReplSessionSnapshot s) => new(
        s.SessionId, s.ModelId, s.Cwd,
        string.IsNullOrWhiteSpace(s.Title) ? null : s.Title,
        string.IsNullOrWhiteSpace(s.AutoTitle) ? null : s.AutoTitle,
        s.StartedAt, s.LastUpdatedAt, s.TurnIndex, FirstUserText(s), s.Bot, s.Profile ?? "coding");

    // A /compact summary is the first user message of a compacted chat; label it by what the user asked, not the summary.
    private static string FirstUserText(ReplSessionSnapshot s)
    {
        var texts = s.History
            .Where(m => m.Role == ChatRole.User.Value)
            .Select(m => m.Contents.FirstOrDefault(c => c.Type == "text")?.Text)
            .Where(t => t is not null)
            .Select(t => t!)
            .ToList();
        var text = texts.FirstOrDefault(t => !ReplCommands.IsCompactedSummary(t))
            ?? (texts.FirstOrDefault() is { } summary ? ReplCommands.StripCompactedPrefix(summary) : string.Empty);
        return text.Length <= MaxPreviewChars ? text : text[..MaxPreviewChars];
    }
}

/// <summary>A memory from <c>fuseraft memory list --json</c>.</summary>
public sealed record WireMemory(string Guid, string Name, string Type, string Description, string Body)
{
    public static WireMemory From(MemoryEntry e) => new(e.Guid, e.Name, e.Type, e.Description, e.Body);
}

/// <summary>An imported context item from <c>fuseraft context list --json</c>.</summary>
public sealed record WireContextItem(
    string Name, string? Description, string SourcePath, DateTime ImportedAt,
    long SizeBytes, IReadOnlyList<WireContextFile> Files)
{
    public static WireContextItem From(ContextItem i) => new(
        i.Name, i.Description, i.SourcePath, i.ImportedAt, i.Files.Sum(f => f.SizeBytes),
        [.. i.Files.Select(f => new WireContextFile(f.RelativePath, f.SizeBytes))]);
}

public sealed record WireContextFile(string RelativePath, long SizeBytes);

/// <summary>A scheduled job from <c>fuseraft schedule list --json</c>.</summary>
public sealed record WireScheduledJob(
    string Name, string? Description, string Cron, string Task, string? Config, string? WorkDir,
    bool Enabled, bool Due, DateTimeOffset CreatedAt, DateTimeOffset? LastRun, DateTimeOffset? NextRun, int? LastExitCode)
{
    public static WireScheduledJob From(ScheduledJob j, DateTimeOffset now) => new(
        j.Name, j.Description, j.Cron, j.Task, j.Config, j.WorkDir,
        j.Enabled, j.Enabled && j.NextRun <= now, j.CreatedAt, j.LastRun, j.NextRun, j.LastExitCode);
}

/// <summary>A plugin from <c>fuseraft plugins --json</c>; <c>Source</c> is <c>builtin</c> or <c>mcp</c>.</summary>
public sealed record WirePlugin(string Name, string Source, IReadOnlyList<WireFunction> Functions)
{
    public static WirePlugin From(string name, string source, IEnumerable<AIFunction> functions) => new(
        name, source, [.. functions.Select(f => new WireFunction(f.Name, f.Description ?? string.Empty))]);
}

public sealed record WireFunction(string Name, string Description);

/// <summary>A model from <c>fuseraft models --json</c>.</summary>
public sealed record WireModel(string Id, bool Current);

/// <summary>A command from the <c>ready</c> event's <c>commands</c>: <c>Usage</c> as /help shows it, such as <c>/model &lt;id&gt; [effort]</c>.</summary>
public sealed record WireCommand(string Usage, string Description);

/// <summary>
/// A global setting from <c>fuseraft settings show --json</c> and <c>fuseraft settings set --json</c>. <c>Value</c> is
/// what the config file holds, null when unset; the setting then takes <c>Default</c>, or the provider's own when that's null too.
/// </summary>
public sealed record WireSetting(
    string Key, string Kind, string Description, string? Value, string? Default,
    double? Min, double? Max, IReadOnlyList<string>? Choices, bool Clearable)
{
    public static WireSetting From(SettingInfo s, UserConfig config) => new(
        s.Key, s.Kind.ToString().ToLowerInvariant(), s.Description, s.Read(config), s.Default,
        s.Min, s.Max, s.Choices, s.Clearable);
}

/// <summary>
/// A chat tool category from <c>fuseraft settings tools --json</c>: whether new chats start with it on, and its tools.
/// <c>Tools</c> is null for the categories only a running chat can list (Skills, MCP servers).
/// </summary>
public sealed record WireToolCategory(
    string Name, string Description, bool Optional, bool Enabled, IReadOnlyList<WireTool>? Tools);

/// <summary>One tool in a <see cref="WireToolCategory"/>, and whether new chats start with it on.</summary>
public sealed record WireTool(string Name, string Description, bool Enabled);
