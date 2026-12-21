using System.Text.Json;
using Microsoft.Extensions.AI;
using Spectre.Console;
using fuseraft.Infrastructure;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Plugins;
using fuseraft.Infrastructure.Storage;
using fuseraft.Infrastructure.Tools;

namespace fuseraft.Cli.Commands.Repl;

internal static partial class ReplCommands
{
    // Category keys safe-mode disables in ToolsByCategory. Same plugin names as
    // ReplSessionContext.SafeModePlugins — the ownership check covers Extended-bucket
    // tools that don't live under these keys.
    private static readonly string[] SafeModeCategories = ReplSessionContext.SafeModePlugins;

    // -------------------------------------------------------------------------
    // /tools
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdToolsAsync(ReplSessionContext ctx, string arg)
    {
        if (ctx.ToolsByCategory.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No tools enabled (--no-tools was set).[/]");
            return CommandResult.Continue;
        }

        if (string.IsNullOrEmpty(arg))
        {
            var activeCnt = ctx.GetActiveTools().Count;
            var deferred  = ctx.DeferredTools.Unloaded.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            AnsiConsole.MarkupLine(
                $"[dim]{activeCnt} tools active " +
                $"({ctx.ToolsByCategory.Count - ctx.DisabledCategories.Count}/{ctx.ToolsByCategory.Count} categories):[/]");
            foreach (var (catName, funcs) in ctx.ToolsByCategory)
            {
                var off = ctx.DisabledCategories.Contains(catName);
                AnsiConsole.MarkupLine(off
                    ? $"  [dim]  [[{Markup.Escape(catName)}]] (disabled)[/]"
                    : $"  [dim]  [[{Markup.Escape(catName)}]][/]");
                if (!off)
                    foreach (var t in funcs)
                    {
                        var blocked = !ctx.PassesCapabilityRestriction(t.Name) || !ctx.PassesSafeMode(t.Name) || !ctx.PassesSafeMode(catName, t);
                        AnsiConsole.MarkupLine(ctx.DisabledTools.Contains(t.Name)
                            ? $"  [dim]    · {Markup.Escape(t.Name)} (disabled)[/]"
                            : blocked
                            ? $"  [dim]    ·[/] {Markup.Escape(t.Name)} [dim](restricted)[/]"
                            : deferred.Contains(t.Name)
                            ? $"  [dim]    ·[/] {Markup.Escape(t.Name)} [dim](deferred)[/]"
                            : $"  [dim]    ·[/] {Markup.Escape(t.Name)}");
                    }
            }
            if (deferred.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine(
                    $"[dim]{deferred.Count} MCP tools are deferred: their schemas aren't sent until the model loads them with " +
                    $"{DeferredTools.FinderName} (repl.deferTools is {ctx.DeferredTools.Threshold}).[/]");
            }
            if (ctx.CapabilityRestrictions.Count > 0)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[dim]Capability restrictions:[/]");
                foreach (var (restrictedPlugin, allowedTags) in ctx.CapabilityRestrictions)
                    AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(restrictedPlugin)}:[/] {Markup.Escape(string.Join(", ", allowedTags))}");
            }
            return CommandResult.Continue;
        }

        var sub  = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var verb = sub[0].ToLowerInvariant();
        var cat  = sub.Length > 1 ? sub[1] : string.Empty;

        if ((verb == "disable" || verb == "enable") && !string.IsNullOrEmpty(cat))
        {
            var on    = verb == "enable";
            var match = ctx.ToolsByCategory.Keys.FirstOrDefault(
                k => k.Equals(cat, StringComparison.OrdinalIgnoreCase));
            var owner = match is null
                ? ctx.ToolsByCategory.FirstOrDefault(kv => kv.Value.Any(f => f.Name.Equals(cat, StringComparison.OrdinalIgnoreCase)))
                : default;
            if (match is not null)
            {
                if (on && ctx.SafeMode && SafeModeCategories.Contains(match, StringComparer.OrdinalIgnoreCase))
                {
                    // Manually re-enabling a category safe mode is managing breaks the
                    // "safe mode on == Shell/Git/Http blocked" guarantee — drop the flag
                    // so it doesn't keep claiming a protection that's no longer in effect
                    // (PassesSafeMode would still block those plugins' tools), and so a
                    // later `/safe-mode on` actually re-applies instead of no-oping on
                    // "already on".
                    ctx.SafeMode = false;
                    ctx.PreSafeDisabled = null;
                    AnsiConsole.MarkupLine("[yellow]Safe mode disengaged[/] [dim](re-enabled a category it was managing).[/]");
                }
                // Rebuild ChatOptions only — FunctionInvokingChatClient reads the tool list
                // from ChatOptions at call time, so Client/StepClient don't need rebuilding.
                ReplToolState.SetCategory(ctx, match, on);
                ctx.ChatOptions = ctx.BuildChatOptions();
                AnsiConsole.MarkupLine($"[dim]{Markup.Escape(match)} tools {(on ? "enabled" : "disabled")}.[/]");
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = $"/tools {verb}", category = match });
            }
            else if (owner.Key is not null)
            {
                var tool = owner.Value.First(f => f.Name.Equals(cat, StringComparison.OrdinalIgnoreCase)).Name;
                if (on) ctx.DisabledTools.Remove(tool); else ctx.DisabledTools.Add(tool);
                ctx.ChatOptions = ctx.BuildChatOptions();
                AnsiConsole.MarkupLine($"[dim]{Markup.Escape(tool)} {(on ? "enabled" : "disabled")}.[/]");
                if (on && ReplToolState.UserDisabled(ctx).Contains(owner.Key))
                    AnsiConsole.MarkupLine($"[dim]{Markup.Escape(owner.Key)} is off, so it stays unavailable until[/] [bold]/tools enable {Markup.Escape(owner.Key)}[/][dim].[/]");
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = $"/tools {verb}", tool });
            }
            else
            {
                AnsiConsole.MarkupLine($"[yellow]No tool or category named[/] {Markup.Escape(cat)}");
                AnsiConsole.MarkupLine($"[dim]Categories: {string.Join(", ", ctx.ToolsByCategory.Keys)}. /tools lists every tool.[/]");
            }
        }
        else if (verb == "save" && sub.Length == 1)
        {
            var config = UserConfigStore.Load().Config ?? new UserConfig();
            var (plugins, disabled) = ReplToolState.AsDefaults(ctx, config.Repl);
            config.Repl.Plugins       = plugins;
            config.Repl.DisabledTools = disabled;
            UserConfigStore.Save(config);
            if (ctx.UserCfg is { } live)
            {
                live.Repl.Plugins       = [.. plugins];
                live.Repl.DisabledTools = [.. disabled];
            }
            AnsiConsole.MarkupLine("[dim]Saved. New chats start with these tools.[/]");
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/tools save", plugins, disabled });
        }
        else if (verb == "reset" && sub.Length == 1)
        {
            ReplToolState.ApplyDefaults(ctx, UserConfigStore.Load().Config?.Repl);
            AnsiConsole.MarkupLine("[dim]Tools set back to the saved defaults.[/]");
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/tools reset" });
        }
        else if (verb == "restrict")
        {
            await CmdToolsRestrictAsync(ctx, cat);
        }
        else if (verb == "unrestrict" && !string.IsNullOrEmpty(cat))
        {
            var removed = ctx.CapabilityRestrictions.Remove(cat);
            if (!removed)
            {
                AnsiConsole.MarkupLine($"[yellow]No restriction active for:[/] {Markup.Escape(cat)}");
            }
            else
            {
                ctx.ChatOptions = ctx.BuildChatOptions();
                AnsiConsole.MarkupLine($"[dim]Restriction on[/] [bold]{Markup.Escape(cat)}[/] [dim]removed.[/]");
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/tools unrestrict", plugin = cat });
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /tools subcommand:[/] {Markup.Escape(arg)}");
            AnsiConsole.MarkupLine("[dim]Usage: /tools                          — list tools by category[/]");
            AnsiConsole.MarkupLine("[dim]       /tools disable <category|tool>  — turn a category or one tool off[/]");
            AnsiConsole.MarkupLine("[dim]       /tools enable <category|tool>   — turn it back on[/]");
            AnsiConsole.MarkupLine("[dim]       /tools save                     — start new chats with the tools on now[/]");
            AnsiConsole.MarkupLine("[dim]       /tools reset                    — go back to the saved defaults[/]");
            AnsiConsole.MarkupLine("[dim]       /tools restrict <plugin> <tag…> — allow only tools tagged <tag> for that plugin[/]");
            AnsiConsole.MarkupLine("[dim]       /tools unrestrict <plugin>      — remove a plugin's restriction[/]");
        }
        ReplToolState.EmitIfBridged(ctx);
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /tools restrict
    // -------------------------------------------------------------------------

    // Fine-grained per-plugin gate — reuses AgentConfig.Capabilities' vocabulary
    // (read/write/delete/run/...) and PluginCapabilityMap.IsAllowed, the same enforcement
    // function orchestration agents are filtered through. Like /safe-mode's PassesSafeMode
    // check, this filters by each tool's own owning plugin via PluginCapabilityMap.GetPlugin,
    // so it also reaches a restricted plugin's tools sitting in the "Extended" category —
    // e.g. `/tools restrict Git read` blocks git_push even though git_push lives in
    // "Extended", not "Git", once --plugins Extended is enabled.
    private static async Task CmdToolsRestrictAsync(ReplSessionContext ctx, string restrictArg)
    {
        var parts = restrictArg.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length == 0)
        {
            if (ctx.CapabilityRestrictions.Count == 0)
            {
                AnsiConsole.MarkupLine("[dim]No capability restrictions active.[/]");
            }
            else
            {
                foreach (var (restrictedPlugin, allowedTags) in ctx.CapabilityRestrictions)
                    AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(restrictedPlugin)}:[/] {Markup.Escape(string.Join(", ", allowedTags))}");
            }
            AnsiConsole.MarkupLine("[dim]Usage: /tools restrict <plugin> <tag> [tag2 …][/]");
            AnsiConsole.MarkupLine($"[dim]Plugins with capability tags: {string.Join(", ", PluginCapabilityMap.KnownPlugins.OrderBy(p => p))}[/]");
            return;
        }

        if (parts.Length == 1)
        {
            AnsiConsole.MarkupLine("[yellow]Usage: /tools restrict <plugin> <tag> [tag2 …][/]");
            AnsiConsole.MarkupLine("[dim]Example: /tools restrict Git read[/]");
            return;
        }

        var plugin = parts[0];
        var tags   = parts[1..].ToList();

        ctx.CapabilityRestrictions[plugin] = tags;
        ctx.ChatOptions = ctx.BuildChatOptions();

        if (!PluginCapabilityMap.KnownPlugins.Contains(plugin))
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Warning:[/] '{Markup.Escape(plugin)}' has no capability-tagged tools — " +
                $"this restriction won't match anything. Known plugins: {string.Join(", ", PluginCapabilityMap.KnownPlugins.OrderBy(p => p))}");
        }
        else
        {
            var known   = PluginCapabilityMap.GetCapabilitiesForPlugin(plugin);
            var matched = tags.Where(t => known.Contains(t)).ToList();
            if (matched.Count == 0)
                AnsiConsole.MarkupLine(
                    $"[yellow]Warning:[/] none of [{Markup.Escape(string.Join(", ", tags))}] are tags {Markup.Escape(plugin)} uses — " +
                    $"this blocks ALL of {Markup.Escape(plugin)}'s tools. {Markup.Escape(plugin)}'s tags are: " +
                    $"{string.Join(", ", known.OrderBy(t => t))}.");
            else if (matched.Count < tags.Count)
                AnsiConsole.MarkupLine(
                    $"[yellow]Warning:[/] {Markup.Escape(plugin)} has no tools tagged " +
                    $"{string.Join(", ", tags.Except(matched, StringComparer.OrdinalIgnoreCase).Select(Markup.Escape))} — " +
                    $"{Markup.Escape(plugin)}'s tags are: {string.Join(", ", known.OrderBy(t => t))}.");
        }

        AnsiConsole.MarkupLine($"[dim]Restricted[/] [bold]{Markup.Escape(plugin)}[/] [dim]to:[/] {Markup.Escape(string.Join(", ", tags))}");
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/tools restrict", plugin, tags });
    }

    // -------------------------------------------------------------------------
    // /safe-mode
    // -------------------------------------------------------------------------

    // Blocks Shell/Git/Http by owning plugin (via PassesSafeMode + category disable), so
    // tools that live in the "Extended" bucket under --plugins Extended are covered too —
    // the same per-tool GetPlugin reach /tools restrict already had — and every MCP tool
    // its server doesn't mark read-only. FileSystem-owned Extended tools are left alone.
    // SafeMode is set before the tool list is rebuilt, since the per-tool checks read it. Any prior /tools restrict on Shell/Git/Http is
    // left untouched in CapabilityRestrictions and remains after /safe-mode off.
    // internal (not private): also invoked from ReplCommand.ExecuteAsync at startup when
    // UserConfig.Repl.SafeModeDefault is set, so a default engages the same real category-
    // disable logic rather than just flipping the SafeMode bool.
    /// <summary>Turns safe mode on without printing anything, for <c>/safe-mode on</c> and a project setting applied mid-chat.</summary>
    internal static async Task EnableSafeModeAsync(ReplSessionContext ctx)
    {
        if (ctx.SafeMode) return;
        // Snapshot prior category disables so /safe-mode off can restore them. CapabilityRestrictions are intentionally
        // not touched: a prior `/tools restrict Git read` (etc.) stays in place under safe mode and after it.
        ctx.PreSafeDisabled = new HashSet<string>(ctx.DisabledCategories, StringComparer.OrdinalIgnoreCase);
        foreach (var c in SafeModeCategories.Where(c => ctx.ToolsByCategory.ContainsKey(c)))
            ctx.DisabledCategories.Add(c);
        ctx.SafeMode    = true;
        ctx.ChatOptions = ctx.BuildChatOptions();
        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/safe-mode on" });
        ReplToolState.EmitIfBridged(ctx);
    }

    internal static async Task<CommandResult> CmdSafeModeAsync(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(ctx.SafeMode
                ? "[dim]Safe mode:[/] [green]on[/]  [dim](Shell, Git, Http blocked by owning plugin — including Extended-bucket tools — and MCP tools not marked read-only)[/]"
                : "[dim]Safe mode:[/] [dim]off[/]");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/safe-mode on[/] [dim]or[/] [bold]/safe-mode off[/][dim].[/]");
            return CommandResult.Continue;
        }

        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.SafeMode)
            {
                AnsiConsole.MarkupLine("[dim]Safe mode is already on.[/]");
            }
            else
            {
                await EnableSafeModeAsync(ctx);
                AnsiConsole.MarkupLine(
                    "[dim]Safe mode[/] [green]on[/][dim]: Shell, Git, Http tools blocked " +
                    "(by owning plugin, including any in the Extended bucket), and MCP tools their server doesn't mark read-only.[/]");
            }
        }
        else if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            if (!ctx.SafeMode)
            {
                AnsiConsole.MarkupLine("[dim]Safe mode is already off.[/]");
            }
            else
            {
                ctx.DisabledCategories.Clear();
                if (ctx.PreSafeDisabled is not null)
                    foreach (var c in ctx.PreSafeDisabled) ctx.DisabledCategories.Add(c);
                ctx.PreSafeDisabled = null;
                ctx.SafeMode        = false;
                ctx.ChatOptions     = ctx.BuildChatOptions();
                AnsiConsole.MarkupLine("[dim]Safe mode[/] [dim]off[/][dim]: prior tool categories restored.[/]");
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/safe-mode off" });
                ReplToolState.EmitIfBridged(ctx);
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /safe-mode argument:[/] {Markup.Escape(arg)}");
            AnsiConsole.MarkupLine("[dim]Usage: /safe-mode     — show current status[/]");
            AnsiConsole.MarkupLine("[dim]       /safe-mode on  — block Shell, Git, Http tools (incl. Extended-bucket)[/]");
            AnsiConsole.MarkupLine("[dim]       /safe-mode off — restore prior tool categories[/]");
        }
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /hitl
    // -------------------------------------------------------------------------

    /// <summary>Turns HITL on (withdrawing auto) or off; returns what to tell the user. Safe mid-turn: approvers read the flag per call.</summary>
    private static string SetHitl(ReplSessionContext ctx, bool on)
    {
        if (on)
        {
            if (ctx.HitlMode && !ctx.Hitl.AutoApproveReadOnly) return "HITL mode is already on.";
            var wasAuto = ctx.HitlMode;   // on + auto -> plain on: only the auto-approval is being withdrawn
            ctx.Hitl.AutoApproveReadOnly = false;
            ctx.HitlMode = true;
            _ = ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/hitl on" });
            return wasAuto
                ? "HITL mode on: every shell command asks again — read-only commands are no longer auto-approved."
                : "HITL mode on: shell commands, FileSystem writes/deletes, Git writes, and Http write-ish calls will ask for y/N approval before running.";
        }

        if (!ctx.HitlMode) return "HITL mode is already off.";
        ctx.HitlMode = false;
        _ = ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/hitl off" });
        return "HITL mode off: those calls run without approval again.";
    }

    private static async Task<CommandResult> CmdHitlAsync(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(HitlStatusMarkup(ctx));
            if (PolicyStatusMarkup(ctx) is { } policyStatus) AnsiConsole.MarkupLine(policyStatus);
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/hitl on[/][dim],[/] [bold]/hitl auto[/][dim],[/] [bold]/hitl smart[/][dim],[/] [bold]/hitl policy <rule>[/] [dim]or[/] [bold]/hitl off[/][dim].[/]");
            return CommandResult.Continue;
        }

        var (verb, rest) = SplitVerb(arg);
        if (verb is "smart" or "policy")
        {
            if (ctx.Approvals?.Policy is not { } policy)
            {
                AnsiConsole.MarkupLine("[yellow]This session has no approvals to set a policy for.[/]");
                return CommandResult.Continue;
            }
            if (verb == "policy" && rest.Length == 0)
            {
                AnsiConsole.MarkupLine(PolicyStatusMarkup(ctx) ?? "[dim]No approval policy: every call HITL covers asks.[/]");
                AnsiConsole.MarkupLine("[dim]Set one with[/] [bold]/hitl policy <rule>[/][dim], e.g.[/] /hitl policy read-only is fine, and writes under ./out[dim];[/] [bold]/hitl smart[/] [dim]uses a built-in one;[/] [bold]/hitl policy off[/] [dim]removes it.[/]");
                return CommandResult.Continue;
            }
            policy.Setting = verb == "smart" ? ReplApprovalPolicy.SmartName : rest;
            if (policy.Active) ctx.HitlMode = true;
            AnsiConsole.MarkupLine(PolicyStatusMarkup(ctx) ?? "[dim]Approval policy off: every call HITL covers asks again.[/]");
            await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = $"/hitl {verb}", policy = policy.Setting });
            return CommandResult.Continue;
        }

        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase) || arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine($"[dim]{Markup.Escape(SetHitl(ctx, on: arg.Equals("on", StringComparison.OrdinalIgnoreCase)))}[/]");
        }
        else if (arg.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.HitlMode && ctx.Hitl.AutoApproveReadOnly)
            {
                AnsiConsole.MarkupLine("[dim]HITL auto mode is already on.[/]");
            }
            else
            {
                ctx.HitlMode = true;
                ctx.Hitl.AutoApproveReadOnly = true;
                AnsiConsole.MarkupLine("[dim]HITL mode[/] [green]auto[/][dim]: provably read-only shell commands (ls, git status, grep, …) run without asking; anything that can change something — including every FileSystem write, Git write, and write-ish Http call — still asks.[/]");
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/hitl auto" });
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /hitl argument:[/] {Markup.Escape(arg)}");
            AnsiConsole.MarkupLine("[dim]Usage: /hitl      — show current status[/]");
            AnsiConsole.MarkupLine("[dim]       /hitl on   — require y/N approval before each shell command, FileSystem write/delete, Git write, or write-ish Http call[/]");
            AnsiConsole.MarkupLine("[dim]       /hitl auto — like on, but provably read-only shell commands (ls, git status, grep, …) run without asking[/]");
            AnsiConsole.MarkupLine("[dim]       /hitl smart — like on, but a small model lets through calls a built-in rule finds safe, and asks for the rest[/]");
            AnsiConsole.MarkupLine("[dim]       /hitl policy <rule> — the same with your own rule in plain words; /hitl policy off removes it[/]");
            AnsiConsole.MarkupLine("[dim]       /hitl off  — run those calls without approval (\"never\" answers still block)[/]");
        }
        return CommandResult.Continue;
    }

    private static string? PolicyStatusMarkup(ReplSessionContext ctx) =>
        ctx.Approvals?.Policy?.Setting is not { } setting ? null
        : setting.Equals(ReplApprovalPolicy.SmartName, StringComparison.OrdinalIgnoreCase)
            ? "[dim]Approval policy:[/] [green]smart[/]  [dim](a small model lets through calls that only read, build, test or edit the project, and asks for the rest)[/]"
            : $"[dim]Approval policy:[/] [green]{Markup.Escape(setting)}[/]  [dim](a small model lets through calls this allows, and asks for the rest)[/]";

    private static string HitlStatusMarkup(ReplSessionContext ctx) =>
        !ctx.HitlMode
            ? "[dim]HITL mode:[/] [dim]off[/]"
            : ctx.Hitl.AutoApproveReadOnly
                ? "[dim]HITL mode:[/] [green]auto[/]  [dim](read-only shell commands run without asking; shell commands that can change something, FileSystem writes/deletes, Git writes, and Http write-ish calls ask for y/N approval)[/]"
                : "[dim]HITL mode:[/] [green]on[/]  [dim](shell commands, FileSystem writes/deletes, Git writes, and Http write-ish calls ask for y/N approval before running)[/]";

    // -------------------------------------------------------------------------
    // /adversarial
    // -------------------------------------------------------------------------

    private static CommandResult CmdAdversarial(ReplSessionContext ctx, string arg)
    {
        if (string.IsNullOrEmpty(arg))
        {
            AnsiConsole.MarkupLine(ctx.AdversarialMode
                ? "[dim]Adversarial mode:[/] [green]on[/]  [dim](critic agent reviews every /execute step and free-form response)[/]"
                : "[dim]Adversarial mode:[/] [dim]off[/]");
            AnsiConsole.MarkupLine("[dim]Run[/] [bold]/adversarial on[/] [dim]or[/] [bold]/adversarial off[/][dim].[/]");
            return CommandResult.Continue;
        }

        if (arg.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Subagent is null)
            {
                AnsiConsole.MarkupLine("[yellow]Adversarial mode requires tools (started with --no-tools).[/]");
                return CommandResult.Continue;
            }
            ctx.AdversarialMode = true;
            AnsiConsole.MarkupLine("[dim]Adversarial mode[/] [green]on[/][dim]: critic agent will review every /execute step and free-form response.[/]");
            _ = ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/adversarial on" });
        }
        else if (arg.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            ctx.AdversarialMode = false;
            AnsiConsole.MarkupLine("[dim]Adversarial mode[/] [dim]off[/][dim].[/]");
            _ = ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/adversarial off" });
        }
        else
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /adversarial argument:[/] {Markup.Escape(arg)}");
            AnsiConsole.MarkupLine("[dim]Usage: /adversarial     — show current status[/]");
            AnsiConsole.MarkupLine("[dim]       /adversarial on  — enable critic agent for /execute steps and free-form responses[/]");
            AnsiConsole.MarkupLine("[dim]       /adversarial off — disable critic agent[/]");
        }
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /memory
    // -------------------------------------------------------------------------

    private static async Task<CommandResult> CmdMemoryAsync(
        ReplSessionContext ctx, string arg, CancellationToken cancellationToken)
    {
        var parts  = arg.Split(' ', 2, StringSplitOptions.TrimEntries);
        var sub    = parts[0].ToLowerInvariant();
        var memArg = parts.Length > 1 ? parts[1] : string.Empty;

        if (string.IsNullOrEmpty(arg) || sub == "list")
        {
            var all = await ctx.MemoryStore.LoadAllAsync(ctx.Cwd);
            if (all.Count == 0)
                AnsiConsole.MarkupLine("[dim]No memories stored. They are saved automatically on /exit.[/]");
            else
            {
                AnsiConsole.MarkupLine($"[dim]{all.Count} memor{(all.Count == 1 ? "y" : "ies")} stored:[/]");
                foreach (var me in all.OrderBy(e => e.Type).ThenBy(e => e.Name))
                    AnsiConsole.MarkupLine(
                        $"  [dim][[{Markup.Escape(me.Type)}]][/] [bold]{Markup.Escape(me.Name)}[/] — {Markup.Escape(me.Description)}");
            }
        }
        else if (sub == "show")
        {
            if (string.IsNullOrEmpty(memArg))
            {
                AnsiConsole.MarkupLine("[yellow]Usage: /memory show <name>[/]");
            }
            else
            {
                var all   = await ctx.MemoryStore.LoadAllAsync(ctx.Cwd);
                var found = all.FirstOrDefault(e => e.Name.Equals(memArg, StringComparison.OrdinalIgnoreCase));
                if (found is null)
                {
                    if (ctx.JsonMode)
                        ReplJsonBridge.Emit(new { type = "text", text = $"No memory named '{memArg}'." });
                    else
                        AnsiConsole.MarkupLine($"[yellow]No memory named '{Markup.Escape(memArg)}'.[/]");
                }
                else if (ctx.JsonMode)
                {
                    ReplJsonBridge.Emit(new { type = "text", text =
                        $"**{found.Name}** ({found.Type})\n{found.Description}\n\n{found.Body}" });
                }
                else
                {
                    AnsiConsole.MarkupLine($"[bold]{Markup.Escape(found.Name)}[/] [dim]({Markup.Escape(found.Type)})[/]");
                    AnsiConsole.MarkupLine($"[dim]{Markup.Escape(found.Description)}[/]");
                    AnsiConsole.WriteLine();
                    AnsiConsole.WriteLine(found.Body);
                }
            }
        }
        else if (sub == "delete")
        {
            if (string.IsNullOrEmpty(memArg))
            {
                AnsiConsole.MarkupLine("[yellow]Usage: /memory delete <name>[/]");
            }
            else
            {
                var deleted = await ctx.MemoryStore.DeleteAsync(memArg, ctx.Cwd);
                if (deleted) ctx.MemoryCount = (await ctx.MemoryStore.LoadAllAsync(ctx.Cwd)).Count;
                AnsiConsole.MarkupLine(deleted
                    ? $"[dim]Deleted memory '{Markup.Escape(memArg)}'.[/]"
                    : $"[yellow]No memory named '{Markup.Escape(memArg)}'.[/]");
                await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/memory delete", name = memArg });
            }
        }
        else if (sub == "save")
        {
            if (ctx.TurnIndex == 0)
            {
                AnsiConsole.MarkupLine("[dim]No conversation turns yet — nothing to extract.[/]");
            }
            else
            {
                if (!ctx.JsonMode) AnsiConsole.Markup("[dim]extracting memories…[/]");
                try
                {
                    var (saved, removed, parseFailed) = await ReplTurn.ExtractMemoriesAsync(ctx, cancellationToken);
                    if (!ctx.JsonMode) ReplConsole.ClearLine(30);
                    AnsiConsole.MarkupLine(parseFailed
                        ? "[dim](extraction returned unparseable output — memories may not have been saved)[/]"
                        : ReplTurn.DescribeMemoryChanges(saved, removed) is { } changes
                            ? $"[dim]Memory: {changes}[/]"
                            : "[dim]Nothing worth saving found.[/]");
                    await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new
                        { command = "/memory save", saved, removed, parseFailed });
                }
                catch (Exception ex)
                {
                    if (!ctx.JsonMode) ReplConsole.ClearLine(30);
                    AnsiConsole.MarkupLine($"[red]Memory extraction failed:[/] {Markup.Escape(ex.Message)}");
                }
            }
        }
        else
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /memory subcommand:[/] {Markup.Escape(sub)}");
            AnsiConsole.MarkupLine("[dim]Usage: /memory               — list memories[/]");
            AnsiConsole.MarkupLine("[dim]       /memory list          — same[/]");
            AnsiConsole.MarkupLine("[dim]       /memory show <name>   — show full memory[/]");
            AnsiConsole.MarkupLine("[dim]       /memory delete <name> — delete a memory[/]");
            AnsiConsole.MarkupLine("[dim]       /memory save          — extract and save now[/]");
        }
        return CommandResult.Continue;
    }

    // -------------------------------------------------------------------------
    // /events
    // -------------------------------------------------------------------------

    private static async Task CmdEventsAsync(ReplSessionContext ctx, string arg)
    {
        if (!File.Exists(ctx.EventsPath))
        {
            AnsiConsole.MarkupLine($"[dim]No events file found at[/] {Markup.Escape(ctx.EventsPath)}");
            return;
        }

        if (!string.IsNullOrEmpty(arg) && !arg.Equals("stats", StringComparison.OrdinalIgnoreCase))
        {
            AnsiConsole.MarkupLine($"[yellow]Unknown /events subcommand:[/] {Markup.Escape(arg)}");
            AnsiConsole.MarkupLine("[dim]Usage: /events        — show session event stats[/]");
            AnsiConsole.MarkupLine("[dim]       /events stats  — same[/]");
            return;
        }

        var lines        = await File.ReadAllLinesAsync(ctx.EventsPath);
        var turnSet      = new SortedSet<int>();
        var toolCounts   = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var toolsByTurn  = new SortedDictionary<int, List<string>>();
        var tokensByTurn = new SortedDictionary<int, (long Input, long Output)>();
        var totalTools   = 0;
        var totalTurns   = 0;
        long totalInputTokens = 0, totalOutputTokens = 0;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("session", out var sess) || sess.GetString() != ctx.SessionId) continue;
                if (!root.TryGetProperty("event_type", out var etEl)) continue;
                var et = etEl.GetString();

                if (et == "assistant_response")
                {
                    totalTurns++;
                    if (root.TryGetProperty("turn", out var tEl) && tEl.ValueKind == JsonValueKind.Number)
                        turnSet.Add(tEl.GetInt32());
                }

                if (et == EventTypes.ToolCall &&
                    root.TryGetProperty("payload", out var pl) &&
                    pl.TryGetProperty("tool_name", out var tn))
                {
                    var name    = tn.GetString() ?? "unknown";
                    var turnIdx = root.TryGetProperty("turn", out var tEl2) && tEl2.ValueKind == JsonValueKind.Number
                        ? tEl2.GetInt32() : -1;
                    toolCounts[name] = toolCounts.GetValueOrDefault(name) + 1;
                    totalTools++;
                    if (!toolsByTurn.ContainsKey(turnIdx)) toolsByTurn[turnIdx] = [];
                    toolsByTurn[turnIdx].Add(name);
                }

                if (et == EventTypes.TurnEnd &&
                    root.TryGetProperty("payload", out var tp) &&
                    root.TryGetProperty("turn", out var tEl3) && tEl3.ValueKind == JsonValueKind.Number)
                {
                    var inTok  = tp.TryGetProperty("input_tokens",  out var itEl) && itEl.ValueKind == JsonValueKind.Number ? itEl.GetInt64() : 0;
                    var outTok = tp.TryGetProperty("output_tokens", out var otEl) && otEl.ValueKind == JsonValueKind.Number ? otEl.GetInt64() : 0;
                    if (inTok > 0 || outTok > 0)
                    {
                        tokensByTurn[tEl3.GetInt32()] = (inTok, outTok);
                        totalInputTokens  += inTok;
                        totalOutputTokens += outTok;
                    }
                }
            }
            catch { /* skip malformed lines */ }
        }

        foreach (var t in turnSet)
            if (!toolsByTurn.ContainsKey(t)) toolsByTurn[t] = [];

        AnsiConsole.MarkupLine($"  [dim]Session:[/]     {Markup.Escape(ctx.SessionId)}");
        AnsiConsole.MarkupLine($"  [dim]Turns:[/]       {totalTurns}");
        AnsiConsole.MarkupLine($"  [dim]Tool calls:[/]  {totalTools}");
        if (totalInputTokens > 0 || totalOutputTokens > 0)
            AnsiConsole.MarkupLine($"  [dim]Tokens:[/]      {totalInputTokens:N0} in / {totalOutputTokens:N0} out  [dim](actual)[/]");

        if (toolsByTurn.Count > 0)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("  [dim]Per-turn breakdown:[/]");
            foreach (var (turn, tlist) in toolsByTurn)
            {
                var label   = turn >= 0 ? $"turn {turn}" : "unknown";
                var tokSuffix = tokensByTurn.TryGetValue(turn, out var tok)
                    ? $"  [dim]· {tok.Input:N0} in / {tok.Output:N0} out[/]"
                    : string.Empty;
                if (tlist.Count == 0)
                {
                    AnsiConsole.MarkupLine($"    [dim]{label}  (no tool calls)[/]{tokSuffix}");
                }
                else
                {
                    AnsiConsole.MarkupLine($"    [dim]{label}  ({tlist.Count} call{(tlist.Count == 1 ? "" : "s")}):[/]{tokSuffix}");
                    foreach (var t in tlist)
                        AnsiConsole.MarkupLine($"      [dim]·[/] {Markup.Escape(t)}");
                }
            }
        }

        if (toolCounts.Count > 0)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("  [dim]Top tools:[/]");
            foreach (var (name, cnt) in toolCounts.OrderByDescending(kv => kv.Value).Take(10))
                AnsiConsole.MarkupLine($"    [dim]·[/] {Markup.Escape(name)}  [dim]{cnt}x[/]");
        }

        await ctx.Emitter.EmitAsync(EventTypes.Command, payload: new { command = "/events stats" });
    }

    private static void CmdSandbox(ReplSessionContext ctx)
    {
        var included = ctx.IncludedRoots();
        AnsiConsole.MarkupLine(ctx.Yolo
            ? "[yellow]Files:[/]  [dim]not confined (--yolo).[/]"
            : $"[bold]Files:[/]  [dim]confined to[/] {Markup.Escape(ctx.Cwd)}" +
              (included.Count > 0 ? $" [dim]and[/] {Markup.Escape(string.Join(", ", included))}" : string.Empty));

        if (ctx.ShellContainer is not { } container)
        {
            AnsiConsole.MarkupLine(ctx.Yolo
                ? "[yellow]Shell:[/]  [dim]runs on this machine, not confined.[/]"
                : "[bold]Shell:[/]  [dim]runs on this machine, in those folders. A command can still reach anything you can;[/] [bold]--sandbox container[/] [dim]runs commands in a container instead.[/]");
            return;
        }

        var status = container.Status switch
        {
            ContainerShellStatus.Running  => $"[green]running[/] [dim]({Markup.Escape(container.Runtime ?? "")} container {Markup.Escape(container.Name ?? "")})[/]",
            ContainerShellStatus.Starting => "[yellow]starting[/]",
            ContainerShellStatus.Failed   => $"[red]couldn't start:[/] {Markup.Escape(container.Error ?? "")}",
            _                             => $"[dim]{container.Status.ToString().ToLowerInvariant()}[/]",
        };
        AnsiConsole.MarkupLine($"[bold]Shell:[/]  [dim]runs in a container,[/] {status}");
        AnsiConsole.MarkupLine($"  [dim]Image:[/]   {Markup.Escape(container.Image)} [dim]({Markup.Escape(container.ImageReason)})[/]");
        if (container.GeneralImage)
            AnsiConsole.MarkupLine($"           [yellow]No language toolchains:[/] [dim]{Markup.Escape(ContainerShell.ChooseImageHint)}.[/]");
        AnsiConsole.MarkupLine($"  [dim]Network:[/] {(container.Network ? "on" : "off")}");
        AnsiConsole.MarkupLine($"  [dim]Mounted:[/] {Markup.Escape(string.Join(", ", new[] { ctx.Cwd }.Concat(included)))} [dim]at the same paths; anything else is the container's own.[/]");
    }
}
