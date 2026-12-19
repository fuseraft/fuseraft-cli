using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;
using Spectre.Console;
using fuseraft.Core;
using fuseraft.Infrastructure;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.Context;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // -------------------------------------------------------------------------
    // /context
    // -------------------------------------------------------------------------

    private static async Task CmdContextAsync(ReplSessionContext ctx, string arg = "")
    {
        var (verb, target) = SplitVerb(arg);
        switch (verb)
        {
            case "":     break;
            case "pin":
            case "unpin":
            case "drop":
                var message = ContextSteer(ctx.AdaptiveTrimTracker.Pins, ctx.History, verb, target);
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = $"/context {verb}", target });
                Say(ctx, message);
                return;
            default:
                Say(ctx, $"Unknown /context option '{verb}'. Use /context, /context pin <path>, /context unpin <path>, or /context drop <path>.");
                return;
        }

        static int EstMsg(ChatMessage m) =>
            TokenEstimator.EstimateTokens(m.Contents.Sum(AgentContextCompactionFilters.EstimateContentChars));

        var active      = ctx.GetRequestTools();
        var deferred    = ctx.DeferredTools.Unloaded.Count;
        var sysTok      = ctx.History.Where(m => m.Role == ChatRole.System).Sum(EstMsg);
        var userTok     = ctx.History.Where(m => m.Role == ChatRole.User).Sum(EstMsg);
        var asstTok     = ctx.History.Where(m => m.Role == ChatRole.Assistant).Sum(EstMsg);
        var pins        = ctx.AdaptiveTrimTracker.Pins;
        // A dropped result goes out as a short note, so it isn't counted as in context.
        var toolResTok  = ctx.History.Where(m => m.Role == ChatRole.Tool).Sum(m => TokenEstimator.EstimateTokens(m.Contents.Sum(c =>
                              c is FunctionResultContent r && pins.IsDropped(r.CallId)
                                  ? ContextPins.DroppedNote.Length
                                  : AgentContextCompactionFilters.EstimateContentChars(c))));
        var toolTok     = active.Sum(t => TokenEstimator.EstimateTokens(t.JsonSchema.GetRawText().Length));
        // The composition is estimated, so its rows sum to ~100%; the headline prefers the provider's count of the last
        // turn's opening request, falling back to the estimate for a fresh chat or a provider that reports no usage.
        var estTotal    = sysTok + userTok + asstTok + toolResTok + toolTok;
        var actualTotal = ctx.LastActualContextTokens;
        var total       = actualTotal ?? estTotal;
        var tracker     = ctx.AdaptiveTrimTracker;
        var efficiency  = tracker.Meter.Snapshot();
        var compactAt   = (ctx.UserCfg?.Repl?.AutoCompact ?? true) ? ctx.Limits.AutoCompactThreshold : (double?)null;
        var used        = ctx.ContextTokenBudget > 0 ? (double)total / ctx.ContextTokenBudget : 0;
        var items       = ContextOverview.Items(ctx.History, tracker.Pins, outOfRequest: tracker.Meter.OutOfLastRequest());
        var rate        = ctx.TurnTokenDeltas.Count >= 1 ? (int)Math.Round(ctx.TurnTokenDeltas.Average()) : 0;

        var overview = new ContextOverview
        {
            Tokens        = total,
            Budget        = ctx.ContextTokenBudget,
            IsActual      = actualTotal.HasValue,
            BudgetSource  = ModelContextWindow.Describe(ctx.ModelId, ctx.UserCfg?.Repl?.ContextBudget).Source,
            CompactAt     = compactAt,
            Turns         = ctx.TurnIndex,
            Messages      = ctx.History.Count,
            Delta         = ctx.PrevCtxEstimate > 0 ? total - ctx.PrevCtxEstimate : null,
            TokensPerTurn = rate > 0 ? rate : null,
            SessionIn     = ctx.CumulativeInputTokens,
            SessionOut    = ctx.CumulativeOutputTokens,
            Composition   =
            [
                ("system prompt", sysTok, null),
                ($"tools ({active.Count})", toolTok, deferred > 0 ? $"every request; {deferred} MCP tools deferred until find_tools loads them" : "every request"),
                ("your messages", userTok, null),
                ("replies", asstTok, null),
                ("tool results", toolResTok, null),
            ],
            Largest     = items,
            Efficiency  = EfficiencyLines(efficiency),
            Cache       = tracker.Meter.Lifetimes?.For(ctx.ModelId) ?? new CacheLifetime(),
            Suggestions = ContextOverview.Suggest(items, used, compactAt, ctx.ContextTokenBudget,
                              tracker.Meter.RefetchedPaths(), tracker.Pins, efficiency),
        };

        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text = overview.ToMarkdown() });
        else overview.Render();

        ctx.PrevCtxEstimate = total;
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new
        {
            command = "/context",
            estimated_tokens = estTotal,
            actual_context_tokens = actualTotal,
            displayed_tokens = total,
            is_actual = actualTotal.HasValue,
            token_budget = ctx.ContextTokenBudget,
            turns = ctx.TurnIndex,
            breakdown = new { system = sysTok, tools = toolTok, user = userTok, assistant = asstTok, tool_results = toolResTok },
            cumulative_input_tokens = ctx.CumulativeInputTokens,
            cumulative_output_tokens = ctx.CumulativeOutputTokens,
            cumulative_cache_read_tokens = ctx.CumulativeCacheReadTokens,
            efficiency = efficiency.ToPayload(),
            cache_ttl_seconds = (int)overview.Cache.Ttl.TotalSeconds,
            cache_ttl_learned = overview.Cache.Learned,
            suggestions = overview.Suggestions.Select(x => x.Command).ToArray(),
        });
    }

    private static (string Verb, string Target) SplitVerb(string arg)
    {
        arg = arg.Trim();
        var space = arg.IndexOf(' ');
        return space < 0 ? (arg.ToLowerInvariant(), "") : (arg[..space].ToLowerInvariant(), arg[(space + 1)..].Trim());
    }

    private static void Say(ReplSessionContext ctx, string message)
    {
        if (ctx.JsonMode) ReplJsonBridge.Emit(new { type = "text", text = message });
        else AnsiConsole.MarkupLine($"  {Markup.Escape(message)}");
    }

    /// <summary>Applies /context pin, unpin or drop and says what it did.</summary>
    internal static string ContextSteer(ContextPins pins, IReadOnlyList<ChatMessage> history, string verb, string target)
    {
        if (verb == "pin" && target.Length == 0)
            return pins.Pinned.Count == 0
                ? "Nothing is pinned. /context pin <path> keeps the tool results for paths containing that text from being trimmed."
                : "Pinned: " + string.Join(", ", pins.Pinned);
        if (target.Length == 0) return $"Usage: /context {verb} <path>";

        switch (verb)
        {
            case "pin":
                return pins.Pin(target)
                    ? $"Pinned '{target}': tool results for paths containing it won't be trimmed from requests (compaction can still summarize them)."
                    : $"'{target}' is already pinned.";
            case "unpin":
                return pins.Unpin(target) ? $"Unpinned '{target}'." : $"'{target}' isn't pinned. /context pin lists the pins.";
            default:
                var calls = history.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
                    .Where(c => ContextMeter.AnchorsOf(c).Any(a => a.Contains(target, StringComparison.Ordinal)))
                    .Select(c => c.CallId)
                    .ToHashSet(StringComparer.Ordinal);
                var ids = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>()
                    .Where(r => calls.Contains(r.CallId)).Select(r => r.CallId).ToList();
                if (ids.Count == 0) return $"No tool results in this chat are for a path containing '{target}'.";
                var dropped = pins.Drop(ids);
                return dropped == 0
                    ? $"The results for '{target}' were already dropped."
                    : $"Dropped {dropped} tool result{(dropped == 1 ? "" : "s")} for '{target}' from what the model sees; the chat history keeps them. " +
                      "The next request rewrites that part of the context, so it's served from the provider's cache only up to there.";
        }
    }

    /// <summary>The session's context efficiency in a few plain lines; empty before the first request.</summary>
    internal static List<string> EfficiencyLines(ContextEfficiency e)
    {
        var lines = new List<string>();
        if (e.Requests == 0) return lines;

        lines.Add(e.CacheHitRate is { } rate
            ? $"{ContextOverview.Pct(rate)} of {Compact(e.PromptTokens)} prompt tokens served from cache over {e.Requests:N0} request{(e.Requests == 1 ? "" : "s")}"
            : $"{e.Requests:N0} request{(e.Requests == 1 ? "" : "s")}, no cache usage reported by the provider");
        if (e.ResentTokens > 0)
            lines.Add($"~{Compact(e.ResentTokens)} tool-result tokens resent" +
                (e.UnreferencedResentTokens > 0 ? $", ~{Compact(e.UnreferencedResentTokens)} of them for results never named again" : ""));
        if (e.Offloads > 0)
            lines.Add($"{e.Offloads:N0} large result{(e.Offloads == 1 ? "" : "s")} kept on disk (~{Compact(e.OffloadedTokens)} tokens out of context)" +
                (e.Retrievals > 0 ? $", ~{Compact(e.RetrievalTokens)} read back in {e.Retrievals:N0} read{(e.Retrievals == 1 ? "" : "s")}" : ""));
        else if (e.Retrievals > 0)
            lines.Add($"~{Compact(e.RetrievalTokens)} tokens read back from saved tool output in {e.Retrievals:N0} read{(e.Retrievals == 1 ? "" : "s")}");
        if (e.Evictions > 0)
            lines.Add($"{e.Evictions:N0} tool result{(e.Evictions == 1 ? "" : "s")} cut (~{Compact(e.EvictedTokens)} tokens: " +
                string.Join(", ", e.EvictionsByKind.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value:N0} {kv.Key}")) + ")");
        if (e.Refetches > 0)
            lines.Add($"{e.Refetches:N0} re-fetch{(e.Refetches == 1 ? "" : "es")} of a cut result that hadn't changed (~{Compact(e.RefetchTokens)} tokens)");
        return lines;
    }

    private static string Compact(long n) => ContextOverview.Compact(n);

    // -------------------------------------------------------------------------
    // /max-tokens
    // -------------------------------------------------------------------------

    private static CommandResult CmdMaxTokens(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(ctx.MaxOutputTokens > 0
                ? $"[dim]Max output tokens:[/] [bold]{ctx.MaxOutputTokens:N0}[/]"
                : "[dim]Max output tokens:[/] provider default");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/max-tokens <n>[/] [dim]to set, or[/] [bold]/max-tokens reset[/] [dim]to restore the provider default.[/]");
            return CommandResult.Continue;
        }

        if (arg.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            ctx.MaxOutputTokens = 0;
            ctx.ChatOptions = ctx.BuildChatOptions();
            AnsiConsole.MarkupLine("[dim]Max output tokens reset to provider default.[/]");
            return CommandResult.Continue;
        }

        if (!int.TryParse(arg, out var n) || n <= 0)
        {
            AnsiConsole.MarkupLine($"[yellow]Invalid value:[/] {Markup.Escape(arg)}  [dim](must be a positive integer)[/]");
            return CommandResult.Continue;
        }

        ctx.MaxOutputTokens = n;
        ctx.ChatOptions = ctx.BuildChatOptions();
        AnsiConsole.MarkupLine($"[dim]Max output tokens set to[/] [bold]{n:N0}[/][dim].[/]");
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /temperature
    // -------------------------------------------------------------------------

    private static CommandResult CmdTemperature(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(ctx.Temperature is { } t
                ? $"[dim]Temperature:[/] [bold]{t:0.00}[/]"
                : "[dim]Temperature:[/] provider default");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/temperature <n>[/] [dim]to set (0.0–2.0, lower = more deterministic), or[/] [bold]/temperature reset[/] [dim]to restore the provider default.[/]");
            return CommandResult.Continue;
        }

        if (arg.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Temperature = null;
            ctx.ChatOptions = ctx.BuildChatOptions();
            AnsiConsole.MarkupLine("[dim]Temperature reset to provider default.[/]");
            return CommandResult.Continue;
        }

        if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0.0 || n > 2.0)
        {
            AnsiConsole.MarkupLine($"[yellow]Invalid value:[/] {Markup.Escape(arg)}  [dim](must be a number between 0.0 and 2.0)[/]");
            return CommandResult.Continue;
        }

        ctx.Temperature = n;
        ctx.ChatOptions = ctx.BuildChatOptions();
        AnsiConsole.MarkupLine($"[dim]Temperature set to[/] [bold]{n:0.00}[/][dim].[/]");
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /top-p
    // -------------------------------------------------------------------------

    private static CommandResult CmdTopP(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(ctx.TopP is { } p
                ? $"[dim]Top-p:[/] [bold]{p:0.00}[/]"
                : "[dim]Top-p:[/] provider default");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/top-p <n>[/] [dim]to set (0.0–1.0, nucleus sampling), or[/] [bold]/top-p reset[/] [dim]to restore the provider default.[/]");
            return CommandResult.Continue;
        }

        if (arg.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            ctx.TopP = null;
            ctx.ChatOptions = ctx.BuildChatOptions();
            AnsiConsole.MarkupLine("[dim]Top-p reset to provider default.[/]");
            return CommandResult.Continue;
        }

        if (!double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0.0 || n > 1.0)
        {
            AnsiConsole.MarkupLine($"[yellow]Invalid value:[/] {Markup.Escape(arg)}  [dim](must be a number between 0.0 and 1.0)[/]");
            return CommandResult.Continue;
        }

        ctx.TopP = n;
        ctx.ChatOptions = ctx.BuildChatOptions();
        AnsiConsole.MarkupLine($"[dim]Top-p set to[/] [bold]{n:0.00}[/][dim].[/]");
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /seed
    // -------------------------------------------------------------------------

    private static CommandResult CmdSeed(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(ctx.Seed is { } s
                ? $"[dim]Seed:[/] [bold]{s}[/]"
                : "[dim]Seed:[/] (not set — non-deterministic)");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/seed <n>[/] [dim]to fix sampling for reproducible output, or[/] [bold]/seed reset[/] [dim]to clear it. Support varies by provider.[/]");
            return CommandResult.Continue;
        }

        if (arg.Equals("reset", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Seed = null;
            ctx.ChatOptions = ctx.BuildChatOptions();
            AnsiConsole.MarkupLine("[dim]Seed cleared.[/]");
            return CommandResult.Continue;
        }

        if (!long.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
        {
            AnsiConsole.MarkupLine($"[yellow]Invalid value:[/] {Markup.Escape(arg)}  [dim](must be an integer)[/]");
            return CommandResult.Continue;
        }

        ctx.Seed = n;
        ctx.ChatOptions = ctx.BuildChatOptions();
        AnsiConsole.MarkupLine($"[dim]Seed set to[/] [bold]{n}[/][dim].[/]");
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /provider
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdProviderAsync(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            var epDisplay  = string.IsNullOrEmpty(ctx.ModelConfig.Endpoint) ? "(auto-detected)" : ctx.ModelConfig.Endpoint;
            var keyDisplay = string.IsNullOrEmpty(ctx.ModelConfig.ApiKey)
                ? "(from environment)"
                : $"••••••••  [[{Markup.Escape(ctx.KeyStore.StoreName)}]]";
            AnsiConsole.MarkupLine($"  [dim]Model:[/]    [bold]{Markup.Escape(ctx.ModelId)}[/]");
            AnsiConsole.MarkupLine($"  [dim]Endpoint:[/] {Markup.Escape(epDisplay)}");
            AnsiConsole.MarkupLine($"  [dim]API Key:[/]  {keyDisplay}");
            AnsiConsole.MarkupLine($"  [dim]Config:[/]   {Markup.Escape(UserConfigStore.ConfigPath)}");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/provider setup[/] [dim]to reconfigure.[/]");
            return CommandResult.Continue;
        }

        if (!arg.Equals("setup", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /provider subcommand:[/] {Markup.Escape(arg)}");
            AnsiConsole.MarkupLine("[dim]Usage: /provider          — show current settings[/]");
            AnsiConsole.MarkupLine("[dim]       /provider setup     — reconfigure provider, model, and API key[/]");
            return CommandResult.Continue;
        }

        if (ctx.JsonMode)
        {
            ReplJsonBridge.Emit(new { type = "text", text = "Provider setup requires an interactive terminal and is not available in the VS Code panel.\n\nRun **`fuseraft repl`** in a terminal to reconfigure your provider, model, and API key." });
            return CommandResult.Continue;
        }

        AnsiConsole.WriteLine();
        var (newCfg, newKey, _) = await ReplFactory.RunSetupWizardAsync(ctx.ModelId, ctx.UserCfg);
        if (newCfg is null || newKey is null) return CommandResult.Continue;

        ctx.KeyStored = string.IsNullOrEmpty(newKey) || await KeyStorePersistence.TryStoreAsync(ctx.KeyStore, newCfg, newKey);
        newCfg.ApiKey    = newKey;
        ctx.UserCfg      = newCfg;
        ctx.ModelId      = newCfg.ModelId;
        ctx.Connection   = null; // the provider just chosen replaces the session's --provider/--endpoint
        ctx.ModelConfig  = ReplFactory.BuildModelConfig(ctx.ModelId, ctx.UserCfg);
        try
        {
            var activeTools    = ctx.GetRequestTools();
            var hasTools       = activeTools.Count > 0;
            ctx.Client         = ReplFactory.BuildClient(ctx.ModelConfig, ctx.Factory, hasTools, ctx.AdaptiveTrimTracker, ctx.Emitter, tools: activeTools, limits: ctx.Limits);
            ctx.StepClient     = ReplFactory.BuildClient(ctx.ModelConfig, ctx.Factory, hasTools, ctx.AdaptiveTrimTracker, ctx.Emitter, ReplTurn.StepIterationLimit, activeTools);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ Could not create chat client:[/] {Markup.Escape(ex.Message)}");
            return CommandResult.Continue;
        }

        await ReplTurn.SaveMemoriesBeforeDiscardAsync(ctx);

        var sys = ctx.History.FirstOrDefault(m => m.Role == ChatRole.System);
        ctx.History.Clear();
        FileLedger.Shared.Clear();
        ctx.AdaptiveTrimTracker.ResetContext();
        if (sys is not null) ctx.History.Add(sys);
        ctx.TurnIndex    = 0;
        ctx.LastExtractedTurnIndex = -1;
        ctx.PendingSave  = false;
        UserConfigStore.Save(ctx.UserCfg);
        AnsiConsole.MarkupLine($"[dim]Settings saved to[/] [bold]{Markup.Escape(UserConfigStore.ConfigPath)}[/]");
        if (ctx.KeyStored)
            AnsiConsole.MarkupLine($"[dim]API key stored in[/] [bold]{Markup.Escape(ctx.KeyStore.StoreName)}[/]");
        AnsiConsole.MarkupLine($"[dim]Model:[/] [bold]{Markup.Escape(ctx.ModelId)}[/]  [dim](history cleared)[/]");
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/provider setup", model = ctx.ModelId });
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /model
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdModelAsync(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            var effortDisplay = ctx.ModelConfig.ReasoningEffort is { } e
                ? $"  [dim]Reasoning:[/] [bold]{Markup.Escape(e)}[/]" : string.Empty;
            AnsiConsole.MarkupLine($"  [dim]Model:[/] [bold]{Markup.Escape(ctx.ModelId)}[/]{effortDisplay}");
            AnsiConsole.MarkupLine($"[dim]Run[/] [bold]/model <id> [[effort]][/] [dim]to switch models. Effort is provider-specific, e.g. {string.Join(", ", CommonReasoningEfforts)}.[/]");
            return CommandResult.Continue;
        }

        // Optional second token is reasoning effort: /model grok-4.3 low
        var parts      = arg.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var newModelId = parts[0];
        var newEffort  = parts.Length > 1 ? parts[1].Trim().ToLowerInvariant() : null;

        if (newEffort is not null && newEffort.Contains(' '))
        {
            AnsiConsole.MarkupLine($"[red]✗ Invalid reasoning effort '{Markup.Escape(newEffort)}'.[/] [dim]Expected a single token, e.g. {string.Join(", ", CommonReasoningEfforts)} — support varies by provider.[/]");
            return CommandResult.Continue;
        }

        if (newModelId.Equals(ctx.ModelId, StringComparison.OrdinalIgnoreCase)
            && newEffort == ctx.ModelConfig.ReasoningEffort)
        {
            AnsiConsole.MarkupLine($"[dim]Already using[/] [bold]{Markup.Escape(ctx.ModelId)}[/][dim].[/]");
            return CommandResult.Continue;
        }

        var newConfig   = await ReplFactory.SwitchModelConfigAsync(ctx.Factory, ctx.KeyStore, ctx.ModelConfig, newModelId, newEffort);
        var activeTools = ctx.GetRequestTools();
        var hasTools    = activeTools.Count > 0;
        IChatClient newClient;
        try
        {
            newClient = ReplFactory.BuildClient(newConfig, ctx.Factory, hasTools, ctx.AdaptiveTrimTracker, ctx.Emitter, tools: activeTools, limits: ctx.Limits);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine(
                $"[red]✗ Could not create client for {Markup.Escape(newModelId)}:[/] {Markup.Escape(ex.Message)}");
            if (string.IsNullOrEmpty(newConfig.Endpoint))
                AnsiConsole.MarkupLine(
                    "[dim]A model from another provider needs that provider's key: set its environment variable, or save one with[/] " +
                    "[bold]/provider setup[/][dim]. To use a gateway instead, start fuseraft with[/] [bold]--endpoint[/][dim].[/]");
            return CommandResult.Continue;
        }

        var prevModel   = ctx.ModelId;
        ctx.ModelId     = newModelId;
        ctx.ModelConfig = newConfig;
        ctx.Client      = newClient;
        ctx.StepClient  = ReplFactory.BuildClient(newConfig, ctx.Factory, hasTools, ctx.AdaptiveTrimTracker, ctx.Emitter, ReplTurn.StepIterationLimit, activeTools);

        // Keep the system message identity line current with the new model.
        var sysIdx = ctx.History.FindIndex(m => m.Role == ChatRole.System);
        if (sysIdx >= 0 && ctx.History[sysIdx].Text is { } sysText)
        {
            var updated = sysText.Replace(
                $"running on {prevModel}", $"running on {newModelId}",
                StringComparison.OrdinalIgnoreCase);
            ctx.History[sysIdx] = new ChatMessage(ChatRole.System, updated);
        }

        var effortSuffix = newEffort is not null ? $" [dim](reasoning: {Markup.Escape(newEffort)})[/]" : string.Empty;
        AnsiConsole.MarkupLine(
            $"[dim]Model:[/] [bold]{Markup.Escape(prevModel)}[/] [dim]→[/] [bold]{Markup.Escape(newModelId)}[/]{effortSuffix}  " +
            $"[dim](history preserved)[/]");
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/model", model = newModelId, prev = prevModel, reasoning_effort = newEffort });
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /reasoning
    // -------------------------------------------------------------------------

    // Common values across providers — shown as a hint only. Not an enforced allow-list:
    // accepted effort levels are provider- and model-specific and keep growing (e.g. "xhigh",
    // "max"), so fuseraft passes the value through verbatim rather than gating on a fixed enum.
    private static readonly string[] CommonReasoningEfforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    private static async Task<CommandResult> CmdReasoningAsync(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            var current = ctx.ModelConfig.ReasoningEffort ?? "(not set)";
            AnsiConsole.MarkupLine($"  [dim]Reasoning effort:[/] [bold]{Markup.Escape(current)}[/]");
            AnsiConsole.MarkupLine($"[dim]Run[/] [bold]/reasoning <effort>[/] [dim]to change. Common values: {string.Join(", ", CommonReasoningEfforts)} — support varies by provider.[/]");
            return CommandResult.Continue;
        }

        var effort = arg.Trim().ToLowerInvariant();
        if (effort.Contains(' '))
        {
            AnsiConsole.MarkupLine($"[red]✗ Invalid value '{Markup.Escape(effort)}'.[/] [dim]Expected a single token, e.g. {string.Join(", ", CommonReasoningEfforts)}.[/]");
            return CommandResult.Continue;
        }

        var prev = ctx.ModelConfig.ReasoningEffort;
        if (effort == prev)
        {
            AnsiConsole.MarkupLine($"[dim]Reasoning effort already set to[/] [bold]{Markup.Escape(effort)}[/][dim].[/]");
            return CommandResult.Continue;
        }

        ctx.ModelConfig = ctx.ModelConfig with { ReasoningEffort = effort };
        var activeTools = ctx.GetRequestTools();
        var hasTools = activeTools.Count > 0;
        try
        {
            ctx.Client     = ReplFactory.BuildClient(ctx.ModelConfig, ctx.Factory, hasTools, ctx.AdaptiveTrimTracker, ctx.Emitter, tools: activeTools, limits: ctx.Limits);
            ctx.StepClient = ReplFactory.BuildClient(ctx.ModelConfig, ctx.Factory, hasTools, ctx.AdaptiveTrimTracker, ctx.Emitter, ReplTurn.StepIterationLimit, activeTools);
        }
        catch (Exception ex)
        {
            ctx.ModelConfig = ctx.ModelConfig with { ReasoningEffort = prev };
            AnsiConsole.MarkupLine($"[red]✗ Could not apply reasoning effort:[/] {Markup.Escape(ex.Message)}");
            return CommandResult.Continue;
        }

        var prevDisplay = prev ?? "(none)";
        AnsiConsole.MarkupLine($"[dim]Reasoning:[/] [bold]{Markup.Escape(prevDisplay)}[/] [dim]→[/] [bold]{Markup.Escape(effort)}[/]");
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/reasoning", reasoning_effort = effort, prev = prevDisplay, model = ctx.ModelId });
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /models
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdModelsAsync(ReplSessionContext ctx, CancellationToken cancellationToken)
    {
        fuseraft.Core.Models.Config.ModelConfig resolved;
        try
        {
            resolved = ctx.Factory.Resolve(ctx.ModelConfig);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ Could not resolve provider config:[/] {Markup.Escape(ex.Message)}");
            return CommandResult.Continue;
        }

        var endpoint = resolved.Endpoint.TrimEnd('/');
        var apiKey = !string.IsNullOrEmpty(resolved.ApiKey)
            ? resolved.ApiKey
            : string.IsNullOrEmpty(resolved.ApiKeyEnvVar)
                ? string.Empty
                : Environment.GetEnvironmentVariable(resolved.ApiKeyEnvVar) ?? string.Empty;

        bool isOllama = resolved.Provider.Equals("ollama", StringComparison.OrdinalIgnoreCase);

        List<string> modelIds;
        try
        {
            modelIds = await ProviderModelsClient.FetchAsync(endpoint, apiKey, isOllama, cancellationToken);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
            return CommandResult.Continue;
        }

        if (ctx.JsonMode)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"## Available Models ({modelIds.Count})\n");
            foreach (var m in modelIds)
                sb.AppendLine($"- `{m}`{(m.Equals(ctx.ModelId, StringComparison.OrdinalIgnoreCase) ? " ← current" : "")}");
            ReplJsonBridge.Emit(new { type = "text", text = sb.ToString() });
            return CommandResult.Continue;
        }

        AnsiConsole.MarkupLine($"  [dim]Available models from[/] [bold]{Markup.Escape(endpoint)}[/] [dim]({modelIds.Count})[/]");
        AnsiConsole.WriteLine();
        foreach (var m in modelIds)
        {
            if (m.Equals(ctx.ModelId, StringComparison.OrdinalIgnoreCase))
                AnsiConsole.MarkupLine($"  [bold green]{Markup.Escape(m)}[/] [dim]← current[/]");
            else
                AnsiConsole.MarkupLine($"  {Markup.Escape(m)}");
        }

        return CommandResult.Continue;
    }
}
