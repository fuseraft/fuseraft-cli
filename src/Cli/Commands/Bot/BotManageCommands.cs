using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;
using YamlDotNet.Serialization;
using fuseraft.Cli.Bots;
using fuseraft.Cli.Protocol;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

public sealed class BotNewSettings : CommandSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot's name: lowercase letters, digits, '-' or '_'.")]
    public string Name { get; set; } = string.Empty;

    [CommandOption("-d|--description <TEXT>")]
    [Description("One line saying what the bot is for. Asked for when missing and you're at a terminal.")]
    public string? Description { get; set; }

    [CommandOption("-g|--goal <TEXT>")]
    [Description("The ongoing outcome it works toward. Asked for when missing and you're at a terminal.")]
    public string? Goal { get; set; }

    [CommandOption("-m|--model <ID>")]
    [Description("Model to run it on. Default: your configured model.")]
    public string? Model { get; set; }

    [CommandOption("--tools <LIST>")]
    [Description("Comma-separated tool names, or * for the REPL's usual set. Default: read-only.")]
    public string? Tools { get; set; }

    [CommandOption("--cron <EXPR>")]
    [Description("Wake on this cron schedule, in your local time. Repeatable.")]
    public string[]? Cron { get; set; }

    [CommandOption("--event <NAME>")]
    [Description("Wake on an event: ciFailed, issueOpened or mail. Repeatable.")]
    public string[]? Event { get; set; }

    [CommandOption("--allow <RULE>")]
    [Description("Allow a tool call while nobody is watching: a tool name, 'shell', or 'shell: <command prefix>'. Repeatable.")]
    public string[]? Allow { get; set; }

    [CommandOption("--ask <RULE>")]
    [Description("Have a person approve a call every time, even if --allow covers it: 'shell: terraform apply', a tool name, or 'path: <glob>'. Repeatable.")]
    public string[]? Ask { get; set; }

    [CommandOption("--deny <RULE>")]
    [Description("Refuse a call outright, with nobody asked: 'shell: kubectl delete', a tool name, or 'path: <glob>'. Repeatable.")]
    public string[]? Deny { get; set; }

    [CommandOption("--team <PATH>")]
    [Description("A team file it may run with bot_run_team, as a path from the project root (.fuseraft/config/swe.yaml). Repeatable.")]
    public string[]? Team { get; set; }

    [CommandOption("--team-minutes <N>")]
    [Description("Wall-clock minutes one team run may take (budget.maxTeamMinutes). Default: 120. Needs --team.")]
    public int? TeamMinutes { get; set; }

    [CommandOption("--worktree")]
    [Description("Give the bot its own git worktree on branch bots/<name> instead of working in the checkout.")]
    public bool Worktree { get; set; }

    [CommandOption("--by <NAME>")]
    [Description("Who creates it, for the audit log, when a program acts for a person (fuseraft-web does).")]
    public string? By { get; set; }

    [CommandOption("--personal")]
    [Description("A bot of your own: its file goes in your fuseraft home, not the project, and it runs only where it's defined.")]
    public bool Personal { get; set; }

    [CommandOption("--json")]
    [Description("Print the new bot as one JSON object to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft bot new</c>: writes <c>.fuseraft/bots/&lt;name&gt;.md</c> (or a personal one in your home), checked before it's written.</summary>
public sealed class BotNewCommand : Command<BotNewSettings>
{
    public override int Execute(CommandContext context, BotNewSettings settings, CancellationToken cancellationToken)
    {
        int Fail(string message)
        {
            if (settings.Json) return WireProtocol.WriteError(message);
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(message)}[/]");
            return 1;
        }

        var name = settings.Name.Trim();
        var path = Path.Combine(settings.Personal
            ? BotDefinitionLoader.PersonalDirectory(BotCli.ProjectRoot)
            : BotDefinitionLoader.Directory(BotCli.ProjectRoot), $"{name}.md");
        if (File.Exists(path)) return Fail($"{path} already exists.");
        if (BotDefinitionLoader.LoadAll(BotCli.ProjectRoot).Bots.FirstOrDefault(b => b.Name == name) is { } taken)
            return Fail($"There's already a bot named '{name}' ({taken.SourcePath}).");

        var interactive = !settings.Json && !Console.IsInputRedirected;
        var description = settings.Description ?? (interactive ? AnsiConsole.Ask<string>("What is [bold]" + Markup.Escape(name) + "[/] for? (one line)") : null);
        var goal        = settings.Goal ?? (interactive ? AnsiConsole.Ask<string>("What [bold]ongoing goal[/] does it work toward?") : null);
        if (string.IsNullOrWhiteSpace(description) || string.IsNullOrWhiteSpace(goal))
            return Fail("--description and --goal are required.");

        var content = Render(name, description.Trim(), goal.Trim(), settings);
        var problems = new List<string>();
        if (!BotDefinitionLoader.TryParse(path, content, out var bot, problems) || bot is null)
            return Fail(string.Join("\n", problems.Select(p => p.Replace(path + ": ", ""))));
        bot = bot with { Personal = settings.Personal };

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        var store = new BotStore(BotCli.ProjectRoot, bot.Name);
        store.EnsureNotes();
        // Whoever creates a bot has just chosen what it may do; a bot file that arrives any other way waits for bot enable.
        store.Enable(bot, DateTimeOffset.UtcNow, BotCli.By(settings.By));

        var exposure = string.Join(" ", new[] { BotCli.ExposureWarning(bot), BotCli.AnyCodeWarning(bot) }.OfType<string>()) is { Length: > 0 } w ? w : null;
        if (settings.Json)
        {
            if (exposure is not null) WireProtocol.StderrConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(exposure)}[/]");
            return WireProtocol.WriteItem(WireBot.From(bot, store, DateTimeOffset.UtcNow, withNotes: false));
        }
        AnsiConsole.MarkupLine($"[green]✓[/] Created [bold]{Markup.Escape(path)}[/]");
        if (exposure is not null) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(exposure)}[/]");
        AnsiConsole.MarkupLine("[dim]Edit its instructions, then talk to it with[/] [bold]fuseraft bot chat " + Markup.Escape(name) + "[/][dim], wake it with[/] [bold]fuseraft bot wake " + Markup.Escape(name) + "[/][dim],[/]");
        AnsiConsole.MarkupLine(bot.Triggers.Count > 0
            ? "[dim]and keep[/] [bold]fuseraft bot tick --watch[/] [dim]running (or call fuseraft bot tick from cron) so its triggers fire.[/]"
            : "[dim]or give it a trigger (triggers: in the file) and run[/] [bold]fuseraft bot tick --watch[/][dim].[/]");
        return 0;
    }

    internal static string Render(string name, string description, string goal, BotNewSettings s)
    {
        var fm = new Dictionary<string, object>
        {
            ["description"] = description,
            ["goal"]        = goal,
        };
        if (!string.IsNullOrWhiteSpace(s.Model)) fm["model"] = s.Model.Trim();
        if (!string.IsNullOrWhiteSpace(s.Tools))
            fm["tools"] = s.Tools.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        var triggers = new List<Dictionary<string, string>>();
        foreach (var c in s.Cron ?? []) triggers.Add(new() { ["cron"] = c });
        foreach (var e in s.Event ?? []) triggers.Add(new() { ["event"] = e });
        if (triggers.Count > 0) fm["triggers"] = triggers;
        var approvals = new Dictionary<string, object>();
        if (s.Allow is { Length: > 0 }) approvals["allow"] = s.Allow.ToList();
        if (s.Ask is { Length: > 0 })   approvals["ask"]   = s.Ask.ToList();
        if (s.Deny is { Length: > 0 })  approvals["deny"]  = s.Deny.ToList();
        if (approvals.Count > 0) fm["approvals"] = approvals;
        var budget = new Dictionary<string, long>
        {
            ["maxWakesPerDay"]  = BotBudget.Default.MaxWakesPerDay,
            ["maxAudits"]       = BotBudget.Default.MaxAudits,
            ["maxMinutes"]      = BotBudget.Default.MaxMinutes,
            ["maxTokens"]       = BotBudget.Default.MaxTokens,
            ["maxTokensPerDay"] = BotBudget.Default.MaxTokensPerDay,
        };
        if (s.TeamMinutes is { } teamMinutes) budget["maxTeamMinutes"] = teamMinutes;
        fm["budget"] = budget;
        var teams = (s.Team ?? []).Select(t => t.Trim().Replace('\\', '/')).Where(t => t.Length > 0).Distinct().ToList();
        if (teams.Count > 0) fm["teams"] = teams;
        if (s.Worktree) fm["workspace"] = "worktree";

        var yaml = new SerializerBuilder().Build().Serialize(fm).TrimEnd();
        return $"""
            ---
            {yaml}
            ---
            You are {name}, a bot. Your job: {description}

            Each wake:
            1. Read your notes and the wake message: what woke you, and anything answered or sent to you since.
            2. Check where things stand before you change anything.
            3. Do the next piece of work toward your goal. Keep each change small enough to review.
            4. Save your notes, and end with a short report.

            Ask a person (bot_ask_person) before anything you can't undo.
            """.Replace("\r\n", "\n") + "\n";
    }
}

public sealed class BotInboxSettings : CommandSettings
{
    [CommandArgument(0, "[name]")]
    [Description("Only this bot's inbox. Default: every bot's.")]
    public string? Name { get; set; }

    [CommandOption("--all")]
    [Description("Include answered items, not only the ones waiting.")]
    public bool All { get; set; }

    [CommandOption("--json")]
    [Description("Print one JSON object to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft bot inbox</c>: what the bots are waiting on a person for.</summary>
public sealed class BotInboxCommand : Command<BotInboxSettings>
{
    public override int Execute(CommandContext context, BotInboxSettings settings, CancellationToken cancellationToken)
    {
        IEnumerable<BotDefinition> bots;
        if (settings.Name is { Length: > 0 } name)
        {
            if (BotCli.Find(name, settings.Json) is not var (one, _)) return 1;
            bots = [one];
        }
        else bots = BotDefinitionLoader.LoadAll(BotCli.ProjectRoot).Bots;

        var items = bots
            .SelectMany(b => new BotStore(BotCli.ProjectRoot, b.Name).LoadInbox()
                .Where(i => settings.All || i.Status == BotInboxStatus.Pending)
                .Select(i => WireBotInboxItem.From(b, i)))
            .OrderBy(i => i.CreatedAt)
            .ToList();
        if (settings.Json) return WireProtocol.WriteList(items);

        if (items.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]Nothing waiting.[/]");
            return 0;
        }
        foreach (var i in items)
        {
            var status = i.Status == BotInboxStatus.Pending ? ""
                : $" [dim]({i.Status}{(i.ResolvedBy is { } who ? $" by {Markup.Escape(who)}" : "")}{(i.Answer is { } a ? $": {Markup.Escape(a)}" : "")})[/]";
            var approvers = i.Status == BotInboxStatus.Pending && i.Approvers.Count > 0 ? $" [dim](approved by {Markup.Escape(string.Join(", ", i.Approvers))})[/]" : "";
            AnsiConsole.MarkupLine($"[yellow]{i.Id}[/] [bold]{Markup.Escape(i.Bot)}[/] {(i.Kind == BotInboxKinds.Question ? "asks" : "wants to")} {Markup.Escape(i.Description)}{approvers}{status}");
        }
        AnsiConsole.MarkupLine("\n[dim]Answer with[/] [bold]fuseraft bot approve <bot> <id> [[--always]][/][dim],[/] [bold]fuseraft bot deny <bot> <id>[/][dim] or[/] [bold]fuseraft bot answer <bot> <id> \"…\"[/][dim].[/]");
        return 0;
    }
}

public sealed class BotResolveSettings : CommandSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot.")]
    public string Name { get; set; } = string.Empty;

    [CommandArgument(1, "<id>")]
    [Description("The inbox item, from fuseraft bot inbox.")]
    public string Id { get; set; } = string.Empty;

    [CommandArgument(2, "[text]")]
    [Description("approve: ignored. deny: the reason, passed to the bot. answer: the answer.")]
    public string? Text { get; set; }

    [CommandOption("--always")]
    [Description("approve: allow the same kind of call from now on (the item's suggested rule), not just once.")]
    public bool Always { get; set; }

    [CommandOption("--by <NAME>")]
    [Description("Who is answering, for the record, when a program answers for a person (fuseraft-web does). Default: your git user.name on this machine.")]
    public string? By { get; set; }

    [CommandOption("--json")]
    [Description("Print the resolved item as one JSON object to stdout (see docs/protocol.md).")]
    public bool Json { get; set; }
}

/// <summary><c>fuseraft bot approve|deny|answer</c>: resolves one inbox item. The bot hears about it at its next wake.</summary>
public sealed class BotResolveCommand : AsyncCommand<BotResolveSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotResolveSettings settings, CancellationToken cancellationToken)
    {
        var verb = context.Name;
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;

        var by = settings.By?.Trim() is { Length: > 0 } named ? named[..Math.Min(named.Length, 100)]
            : await new BotCrew(BotCli.ProjectRoot).LabelAsync(cancellationToken);
        var item = BotInboxResolver.Resolve(bot, store, verb, settings.Id, settings.Text, settings.Always, by, out var error);
        if (item is null)
        {
            if (settings.Json) return WireProtocol.WriteError(error!);
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(error!)}[/]");
            return 1;
        }

        if (settings.Json) return WireProtocol.WriteItem(WireBotInboxItem.From(bot, item));
        var how = item.Status switch
        {
            BotInboxStatus.Approved => item.Always ? $"Allowed from now on ({item.Request?.SuggestedRule()})" : "Approved once",
            BotInboxStatus.Denied   => "Denied",
            _                       => "Answered",
        };
        AnsiConsole.MarkupLine($"[green]✓[/] {how}: {Markup.Escape(item.Describe())}");
        if (settings.Always && !item.Always && item.Status == BotInboxStatus.Approved)
            AnsiConsole.MarkupLine(item.Request is { } asked && BotPolicy.Asks(bot, asked)
                ? "[yellow]⚠ The bot's approvals.ask covers it, so a person approves it every time: it's approved once.[/]"
                : "[yellow]⚠ That command chains, pipes or redirects, which no rule allows from now on: it's approved once.[/]");
        if (item.Always)
            AnsiConsole.MarkupLine(item.RuleAddedTo is { } file
                ? $"[dim]Added to {Markup.Escape(Path.GetRelativePath(BotCli.ProjectRoot, file))}: commit it, so the rule is reviewed with the code. The bot stays enabled.[/]"
                : "[dim]Kept as a grant on this machine: the bot file couldn't be edited safely (add the rule to approvals.allow yourself to share it).[/]");
        AnsiConsole.MarkupLine($"[dim]{Markup.Escape(bot.Name)} hears about it at its next wake (fuseraft bot wake {Markup.Escape(bot.Name)} to wake it now).[/]");
        return 0;
    }
}

public sealed class BotSendSettings : CommandSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot to send to.")]
    public string Name { get; set; } = string.Empty;

    [CommandArgument(1, "<message>")]
    [Description("The message. It's given to the bot at its next wake, and wakes it when it has a mail trigger.")]
    public string Message { get; set; } = string.Empty;

    [CommandOption("--by <NAME>")]
    [Description("Who sends it, for the bot and the audit log, when a program sends for a person (fuseraft-web does).")]
    public string? By { get; set; }
}

/// <summary><c>fuseraft bot send</c>: leaves a bot a message, as another bot of the crew would.</summary>
public sealed class BotSendCommand : Command<BotSendSettings>
{
    public override int Execute(CommandContext context, BotSendSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, json: false) is not var (bot, store)) return 1;
        try
        {
            var by = BotCli.By(settings.By);
            BotMail.Send(store, settings.By is { Length: > 0 } ? by : "a person", settings.Message);
            BotAudit.Append(store, new BotAuditEntry { At = DateTimeOffset.UtcNow, Event = BotAuditEvents.Message, Where = "mail", By = by,
                                                       Detail = settings.Message.Length > 200 ? settings.Message[..200] + "…" : settings.Message });
        }
        catch (ArgumentException ex)
        {
            AnsiConsole.MarkupLine($"[red]✗ {Markup.Escape(ex.Message)}[/]");
            return 1;
        }
        var wakesOnMail = bot.Triggers.Any(t => t.Event == BotEvents.Mail);
        AnsiConsole.MarkupLine($"[green]✓[/] Sent. {Markup.Escape(bot.Name)} reads it at its next wake{(wakesOnMail ? ", which its mail trigger starts at the next tick" : "")}.");
        return 0;
    }
}

/// <summary><c>fuseraft bot pause|resume</c>: stops a bot's triggers waking it, or lets them again.</summary>
public sealed class BotEnableSettings : BotNameSettings
{
    [CommandOption("-y|--yes")]
    [Description("Enable without asking. Needed when nobody is at the terminal.")]
    public bool Yes { get; set; }

    [CommandOption("--by <NAME>")]
    [Description("Who enables it, for the audit log, when a program acts for a person (fuseraft-web does).")]
    public string? By { get; set; }
}

public sealed class BotPauseSettings : BotNameSettings
{
    [CommandOption("--by <NAME>")]
    [Description("Who pauses or resumes it, for the audit log, when a program acts for a person (fuseraft-web does).")]
    public string? By { get; set; }
}

/// <summary>
/// <c>fuseraft bot enable</c>: shows what a bot may do with nobody watching and, once a person agrees, lets its
/// triggers and <c>bot wake</c> run it here. Needed for a bot file that came with a pull or a clone, and again after
/// its model, tools, approvals, triggers, workspace or budget change.
/// </summary>
public sealed class BotEnableCommand : Command<BotEnableSettings>
{
    public override int Execute(CommandContext context, BotEnableSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;
        if (!settings.Json)
        {
            var b = bot;
            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(b.Name)}[/] [dim]{Markup.Escape(b.SourcePath)}[/]");
            AnsiConsole.MarkupLine($"  model      {Markup.Escape(b.Model ?? "(default)")}");
            AnsiConsole.MarkupLine($"  tools      {Markup.Escape(b.Tools is null ? "read-only" : b.AllTools ? "all" : string.Join(", ", b.Tools))}");
            AnsiConsole.MarkupLine($"  allowed    {Markup.Escape(b.Allow.Count == 0 ? "nothing that needs approval" : string.Join(", ", b.Allow))} [dim](with nobody asked)[/]");
            if (b.Ask.Count > 0)  AnsiConsole.MarkupLine($"  asks       {Markup.Escape(BotCli.AskRules(b))} [dim](a person, every time)[/]");
            if (b.Deny.Count > 0) AnsiConsole.MarkupLine($"  refused    {Markup.Escape(string.Join(", ", b.Deny))} [dim](nobody can approve them)[/]");
            foreach (var t in b.Triggers) AnsiConsole.MarkupLine($"  wakes on   {Markup.Escape(t.Describe())}");
            if (b.Triggers.Count == 0) AnsiConsole.MarkupLine("  wakes on   [dim]only bot wake[/]");
            AnsiConsole.MarkupLine($"  workspace  {(b.Workspace == BotWorkspace.Worktree ? "its own worktree" : "this checkout")}");
            foreach (var t in b.Teams) AnsiConsole.MarkupLine($"  runs team  {Markup.Escape(t.Name)} [dim]{Markup.Escape(t.Path)} (up to {b.Budget.MaxTeamMinutes} min, under these approvals)[/]");
            AnsiConsole.MarkupLine($"  budget     {BotCli.BudgetLine(b.Budget)}");
            if (BotCli.AnyCodeWarning(b) is { } anyCode) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(anyCode)}[/]");
            if (BotCli.ExposureWarning(b) is { } exposure) AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(exposure)}[/]");
            if (!settings.Yes)
            {
                if (Console.IsInputRedirected)
                {
                    AnsiConsole.MarkupLine("[red]✗ Nobody to ask: pass --yes to enable it.[/]");
                    return 1;
                }
                if (!AnsiConsole.Confirm($"Let {Markup.Escape(b.Name)} run here with these?", defaultValue: false)) return 1;
            }
        }
        store.Enable(bot, DateTimeOffset.UtcNow, BotCli.By(settings.By));
        if (settings.Json) return WireProtocol.WriteItem(WireBot.From(bot, store, DateTimeOffset.UtcNow, withNotes: false));
        AnsiConsole.MarkupLine($"[green]✓[/] {Markup.Escape(bot.Name)} is enabled. A change to what it may do turns it off until you enable it again.");
        return 0;
    }
}

public sealed class BotPauseCommand : Command<BotPauseSettings>
{
    public override int Execute(CommandContext context, BotPauseSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, settings.Json) is not var (bot, store)) return 1;
        var pause = context.Name == "pause";
        store.UpdateState(s => s.Paused = pause);
        BotAudit.Append(store, new BotAuditEntry { At = DateTimeOffset.UtcNow, Event = pause ? BotAuditEvents.Paused : BotAuditEvents.Resumed,
                                                   Where = pause ? "bot pause" : "bot resume", By = BotCli.By(settings.By) });
        if (settings.Json) return WireProtocol.WriteItem(WireBot.From(bot, store, DateTimeOffset.UtcNow, withNotes: false));
        AnsiConsole.MarkupLine(pause
            ? $"[green]✓[/] {Markup.Escape(bot.Name)} is paused: nothing wakes it until fuseraft bot resume {Markup.Escape(bot.Name)}."
            : $"[green]✓[/] {Markup.Escape(bot.Name)} is running again.");
        return 0;
    }
}

public sealed class BotRemoveSettings : CommandSettings
{
    [CommandArgument(0, "<name>")]
    [Description("The bot to remove.")]
    public string Name { get; set; } = string.Empty;

    [CommandOption("-y|--yes")]
    [Description("Don't ask for confirmation.")]
    public bool Yes { get; set; }

    [CommandOption("--keep-state")]
    [Description("Remove only the bot file; keep its notes, runs, inbox and worktree.")]
    public bool KeepState { get; set; }
}

/// <summary><c>fuseraft bot rm</c>: deletes the bot file and, unless kept, its state and clean worktree.</summary>
public sealed class BotRemoveCommand : AsyncCommand<BotRemoveSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, BotRemoveSettings settings, CancellationToken cancellationToken)
    {
        if (BotCli.Find(settings.Name, json: false) is not var (bot, store)) return 1;
        if (store.WakeLockHolder() is { } holder)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(bot.Name)} is busy ({Markup.Escape(holder)}). Try again when it's done.[/]");
            return 1;
        }

        if (!settings.Yes)
        {
            if (Console.IsInputRedirected)
            {
                AnsiConsole.MarkupLine("[red]✗ Pass --yes to remove a bot without a terminal to confirm at.[/]");
                return 1;
            }
            var what = settings.KeepState ? bot.SourcePath : $"{bot.SourcePath} and its notes, runs and inbox ({store.Root})";
            if (!AnsiConsole.Confirm($"Remove {Markup.Escape(what)}?", defaultValue: false)) return 1;
        }

        File.Delete(bot.SourcePath);
        AnsiConsole.MarkupLine($"[green]✓[/] Removed {Markup.Escape(bot.SourcePath)}");
        if (settings.KeepState) return 0;

        if (await BotWorktree.RemoveAsync(store, BotTriggers.DefaultRunner, cancellationToken) is { } kept)
        {
            AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(kept)}[/]");
            foreach (var entry in Directory.EnumerateFileSystemEntries(store.Root).Where(e => Path.GetFileName(e) != "worktree"))
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
        }
        else if (Directory.Exists(store.Root))
        {
            Directory.Delete(store.Root, recursive: true);
        }
        AnsiConsole.MarkupLine($"[green]✓[/] Removed its state");
        return 0;
    }
}
