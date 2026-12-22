using fuseraft.Cli.Bots;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Commands.Bot;

/// <summary>A bot as <c>bot list --json</c> and <c>bot show --json</c> print it (docs/protocol.md#bot).</summary>
public sealed record WireBot(
    string Name,
    string Description,
    string Goal,
    string? Model,
    IReadOnlyList<string>? Tools,
    IReadOnlyList<WireBotTrigger> Triggers,
    IReadOnlyList<string> Allow,
    string Workspace,
    string TimeZone,
    WireBotBudget Budget,
    bool Paused,
    string? Busy,
    int WakesToday,
    DateTimeOffset? LastWakeAt,
    BotRun? LastRun,
    int PendingInbox,
    int UnreadMail,
    string? SessionId,
    string SourcePath,
    string StateDir,
    string? Notes,
    string Enablement,
    long TokensToday,
    bool Personal,
    IReadOnlyList<string> Deny,
    IReadOnlyList<string> Ask,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Approvers,
    IReadOnlyList<WireBotTeam> Teams)
{
    internal static string EnablementName(BotEnablement e) => e switch
    {
        BotEnablement.Enabled => "enabled",
        BotEnablement.Changed => "changed",
        _                     => "notEnabled",
    };

    internal static WireBot From(BotDefinition bot, BotStore store, DateTimeOffset now, bool withNotes)
    {
        var state = store.LoadState();
        var today = TimeZoneInfo.ConvertTime(now, bot.TimeZone).ToString("yyyy-MM-dd");
        return new WireBot(
            bot.Name, bot.Description, bot.Goal, bot.Model, bot.Tools,
            [.. bot.Triggers.Select(t => new WireBotTrigger(
                t.Cron is not null ? "cron" : "event", t.Cron, t.Event, t.Branch, t.Label, t.Message, t.Describe(),
                BotTriggers.NextCron(bot, t, state.Triggers.GetValueOrDefault(t.Key), now)))],
            [.. bot.Allow.Concat(state.Grants).Distinct(StringComparer.OrdinalIgnoreCase)],
            bot.Workspace == BotWorkspace.Worktree ? "worktree" : "shared",
            bot.TimeZone.Id,
            new WireBotBudget(bot.Budget.MaxWakesPerDay, bot.Budget.MaxAudits, bot.Budget.MaxMinutes, bot.Budget.MaxTokens, bot.Budget.MaxTokensPerDay,
                bot.Budget.MaxTeamMinutes),
            state.Paused,
            store.WakeLockHolder(),
            state.Day == today ? state.WakesToday : 0,
            state.LastWakeAt,
            store.LoadRuns().LastOrDefault(),
            store.LoadInbox().Count(i => i.Status == BotInboxStatus.Pending),
            BotMail.Unread(store).Count,
            state.SessionId,
            bot.SourcePath,
            store.Root,
            withNotes ? store.ReadNotes() : null,
            EnablementName(store.Enablement(bot)),
            state.Day == today ? state.TokensToday : 0,
            bot.Personal,
            bot.Deny,
            bot.Ask,
            bot.Approvers,
            [.. bot.Teams.Select(t => new WireBotTeam(t.Name, t.Path))]);
    }
}

public sealed record WireBotTrigger(
    string Kind, string? Cron, string? Event, string? Branch, string? Label, string? Message, string Description, DateTimeOffset? Next);

public sealed record WireBotBudget(int MaxWakesPerDay, int MaxAudits, int MaxMinutes, long MaxTokens, long MaxTokensPerDay, int MaxTeamMinutes);

/// <summary>A team file a bot may run (<c>teams:</c>).</summary>
public sealed record WireBotTeam(string Name, string Path);

/// <summary>An inbox item with the bot it belongs to, as <c>bot inbox --json</c> prints it.</summary>
public sealed record WireBotInboxItem(
    string Bot, string Id, string Kind, string Status, string Description, BotApprovalRequest? Request,
    string? SuggestedRule, string? Answer, bool Always, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, string? RunId,
    string? ResolvedBy,
    string? RuleAddedTo,
    IReadOnlyList<string> Approvers)
{
    /// <remarks><see cref="Approvers"/> come from the bot file as it is now, so a reviewed change to them applies to waiting items.</remarks>
    internal static WireBotInboxItem From(BotDefinition bot, BotInboxItem i) => new(
        bot.Name, i.Id, i.Kind, i.Status, i.Describe(), i.Request, RuleFor(bot, i.Request), i.Answer, i.Always,
        i.CreatedAt, i.ResolvedAt, i.RunId, i.ResolvedBy, i.RuleAddedTo, bot.ApproversFor(i.Request));

    /// <summary>The rule "approve always" adds; null when the call can only be approved once, as an ask rule's can.</summary>
    internal static string? RuleFor(BotDefinition bot, BotApprovalRequest? request) =>
        request is null || BotPolicy.Asks(bot, request) || BotPolicy.Refusal(bot, request) is not null ? null : request.SuggestedRule();
}

/// <summary>
/// Who runs the project's crew, as <c>crew --json</c> prints it (docs/protocol.md#crew). <see cref="Mode"/>: <c>local</c> (no
/// lease: no remote, or turned off here), <c>here</c>, <c>elsewhere</c>, or <c>unavailable</c> (the remote failed).
/// </summary>
public sealed record WireCrew(
    string Mode,
    string? Holder,
    DateTimeOffset? RenewedAt,
    DateTimeOffset? ExpiresAt,
    string? Problem,
    bool LeaseOff,
    string? TookOverFrom)
{
    internal static WireCrew From(CrewStatus s) => new(
        s.Standing switch
        {
            CrewStanding.Mine        => "here",
            CrewStanding.Theirs      => "elsewhere",
            CrewStanding.Unavailable => "unavailable",
            _                        => "local",
        },
        s.Holder, s.RenewedAt, s.ExpiresAt, s.Problem, s.LeaseOff, s.TookOverFrom);
}
