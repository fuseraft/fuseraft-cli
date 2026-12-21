using fuseraft.Infrastructure;

namespace fuseraft.Cli.Commands.Repl;

/// <summary>
/// Applies a project settings change to the running chat, for the keys that only tighten it or are read as it goes. The
/// rest (model, headers, sandbox, deny lists, policy, plugins) wait for the next start, where nothing half-applies.
/// </summary>
internal static class ReplProjectLive
{
    /// <summary>The keys of <paramref name="changedKeys"/> now in effect in <paramref name="ctx"/>, from its next turn.</summary>
    /// <param name="explicitYolo">Whether the chat started with <c>--yolo</c>, the one thing a project's safe mode gives way to.</param>
    internal static async Task<IReadOnlySet<string>> ApplyAsync(
        ReplSessionContext ctx, string projectDirectory, bool explicitYolo, IReadOnlyCollection<string> changedKeys)
    {
        // Read as a session reads it at startup, so an unapproved file's settings that wait for approval stay unused.
        var session = ProjectSettings.Session(projectDirectory);
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toolsChanged = false;

        foreach (var key in changedKeys)
        {
            switch (key.ToLowerInvariant())
            {
                // Turning it off leaves this chat in safe mode: /safe-mode off is the user's to run.
                case "repl.safemode" when session.SafeMode && !explicitYolo:
                    await ReplCommands.EnableSafeModeAsync(ctx);
                    applied.Add(key);
                    break;

                // Only what's newly off is applied: something taken off the list may be off for another reason.
                case "repl.disabledtools":
                    var before = new HashSet<string>(ctx.ProjectDisabledTools, StringComparer.OrdinalIgnoreCase);
                    var now    = session.DisabledTools.Concat(ReplProfile.Disabled(ctx.Profile)).ToList();
                    foreach (var entry in now.Where(e => !before.Contains(e)))
                    {
                        if (ctx.ToolsByCategory.Keys.FirstOrDefault(k => k.Equals(entry, StringComparison.OrdinalIgnoreCase)) is { } category)
                            ReplToolState.SetCategory(ctx, category, on: false);
                        else
                            ctx.DisabledTools.Add(entry);
                        toolsChanged = true;
                    }
                    ctx.ProjectDisabledTools = now;
                    if (!before.Except(now, StringComparer.OrdinalIgnoreCase).Any()) applied.Add(key);
                    break;

                case "repl.maxturninputtokens":
                    ctx.ProjectMaxTurnInputTokens = session.MaxTurnInputTokens;
                    applied.Add(key);
                    break;

                // Unused until the file is approved, so it applies now only once it is (or when it's removed).
                case "memory.model" when session.Approved || session.File.MemoryModel is null:
                    ctx.ProjectMemoryModel = session.MemoryModel;
                    applied.Add(key);
                    break;
            }
        }

        if (toolsChanged)
        {
            ctx.ChatOptions = ctx.BuildChatOptions();
            ReplToolState.EmitIfBridged(ctx);
        }
        return applied;
    }
}
