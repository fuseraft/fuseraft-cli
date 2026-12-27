using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Spectre.Console.Cli;
using fuseraft.Core;
using fuseraft.Infrastructure.Agents.Acp;

namespace fuseraft.Cli.Commands;

/// <summary>Settings for <c>fuseraft govern</c>.</summary>
public sealed class GovernSettings : CommandSettings
{
    [CommandOption("--policy <path>")]
    [Description("The policy a fuseraft run wrote for this session. Without it, the defaults apply with the project as the sandbox.")]
    public string? Policy { get; init => field = value is null ? null : FuseraftPaths.ExpandTilde(value); }
}

/// <summary>
/// A Claude Code PreToolUse hook: reads the tool call on stdin, refuses it when fuseraft's policy does, and records each
/// refusal (to the run that started the session, or to a hash-chain audit file of its own).
/// </summary>
public sealed class GovernCommand : AsyncCommand<GovernSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, GovernSettings settings, CancellationToken cancellationToken)
    {
        JsonObject input;
        try { input = JsonNode.Parse(await Console.In.ReadToEndAsync(cancellationToken)) as JsonObject ?? []; }
        catch (JsonException)
        {
            await Console.Error.WriteLineAsync("fuseraft govern: expected a Claude Code hook's JSON on stdin.");
            return 1;
        }

        GovernPolicy policy;
        try
        {
            policy = settings.Policy is { } path
                ? JsonSerializer.Deserialize<GovernPolicy>(await File.ReadAllTextAsync(path, cancellationToken), GovernPolicy.Json) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Without its policy the hook can't tell what's allowed; it refuses rather than let everything through.
            Console.Out.Write(ClaudeCodeHook.Output($"the policy file '{settings.Policy}' couldn't be read ({ex.Message})."));
            return 0;
        }

        var cwd = input["cwd"]?.GetValue<string>() is { Length: > 0 } c ? c : Directory.GetCurrentDirectory();
        var (denial, tool, target) = ClaudeCodeHook.Decide(input, ClaudeCodeHook.Plugins(policy, cwd));
        if (denial is null) return 0;

        try
        {
            if (policy.DecisionsPath is { } decisions)
            {
                var line = JsonSerializer.Serialize(new GovernDecision(tool, target, denial, DateTimeOffset.UtcNow), GovernPolicy.Json);
                await File.AppendAllTextAsync(decisions, line + "\n", cancellationToken);
            }
            else
            {
                var sessionId = input["session_id"]?.GetValue<string>();
                AuditChainFile.Append(AuditChainFile.StandalonePath(cwd, sessionId), $"claude-code:{policy.Agent ?? "session"}",
                    $"ToolCallBlocked:{tool}:{target}", "deny");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync($"fuseraft govern: the refusal couldn't be recorded ({ex.Message}).");
        }

        Console.Out.Write(ClaudeCodeHook.Output(denial));
        return 0;
    }
}
