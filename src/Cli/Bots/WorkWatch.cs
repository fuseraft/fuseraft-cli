using fuseraft.Core.Bots;

namespace fuseraft.Cli.Bots;

/// <summary>
/// Watches work items for ones that stopped moving. An item a bot has had unchanged for its <c>budget.maxItemMinutes</c>
/// is nudged (a message to the bot, which wakes one with a mail trigger); unchanged as long again, it goes to the
/// exception queue for the bot's <c>escalate</c> person. Run by the tick on the machine that runs the crew.
/// </summary>
internal static class WorkWatch
{
    public const string From = "fuseraft";

    /// <summary>What it did, one line each, for the tick to print.</summary>
    public static IReadOnlyList<string> Check(string projectRoot, IReadOnlyList<BotDefinition> bots, DateTimeOffset now)
    {
        var store = new WorkItemStore(projectRoot, () => now);
        if (!File.Exists(store.ItemsPath)) return [];
        var said = new List<string>();
        foreach (var item in store.Load().Where(i => WorkStates.IsActive(i.State) && i.Owner is not null))
        {
            var bot = bots.FirstOrDefault(b => b.Name == item.Owner);
            if (bot is null) continue;
            var limit = TimeSpan.FromMinutes(bot.Budget.MaxItemMinutes);
            if (item.Nudges == 0 && now - item.UpdatedAt >= limit)
            {
                try
                {
                    BotMail.Send(new BotStore(projectRoot, bot.Name), From,
                        $"Work item {item.Id} (\"{item.Title}\") has been {item.State} with you since {item.UpdatedAt:yyyy-MM-dd HH:mm} UTC with no change. " +
                        $"Move it on with work_update or work_pass, or put it in the exception queue with work_block and why. " +
                        $"If it's still unchanged by {(now + limit):yyyy-MM-dd HH:mm} UTC, it goes to {bot.Escalate ?? "a person"}.");
                }
                catch (ArgumentException) { continue; }
                store.Touch(all =>
                {
                    if (all.FirstOrDefault(i => i.Id == item.Id) is not { } it) return;
                    it.Nudges   = 1;
                    it.NudgedAt = now;
                    it.History.Add(new WorkEvent { At = now, By = From, State = it.State, Station = it.Station, Note = $"nudged {bot.Name}: no change since {it.UpdatedAt:yyyy-MM-dd HH:mm} UTC" });
                });
                said.Add($"Nudged {bot.Name} about {item.Id}: no change for {Minutes(now - item.UpdatedAt)}.");
            }
            else if (item.Nudges > 0 && item.NudgedAt is { } nudged && now - nudged >= limit)
            {
                WorkFlow.Block(store, item.Id, From,
                    $"stuck: {bot.Name} made no change since {item.UpdatedAt:yyyy-MM-dd HH:mm} UTC, and nothing after a nudge at {nudged:yyyy-MM-dd HH:mm} UTC",
                    bot.Escalate);
                said.Add($"{item.Id} is stuck with {bot.Name}: it waits on {bot.Escalate ?? "a person"} now.");
            }
        }
        said.AddRange(Dropped(store, projectRoot, bots, now));
        return said;
    }

    /// <summary>
    /// Queued items a station's wakes were told about <see cref="BotTriggers.MaxOffers"/> times without taking them (each
    /// wake failed, was stopped, or passed the item over): they go to the exception queue for the bot's escalate person
    /// rather than wait unseen.
    /// </summary>
    private static IEnumerable<string> Dropped(WorkItemStore store, string projectRoot, IReadOnlyList<BotDefinition> bots, DateTimeOffset now)
    {
        var ready = store.Load().Where(i => i.State == WorkStates.Queued).ToList();
        foreach (var bot in bots)
        {
            var key = bot.Triggers.FirstOrDefault(t => t.Event == BotEvents.Work)?.Key;
            if (key is null || !ready.Any(i => i.Station == bot.Name)) continue;
            var offers = BotTriggers.ParseOffered(new BotStore(projectRoot, bot.Name).LoadState().Triggers.GetValueOrDefault(key)?.Cursor);
            var expiry = BotTriggers.OfferExpiry(bot).Ticks;
            foreach (var item in ready.Where(i => i.Station == bot.Name))
            {
                if (!offers.TryGetValue(item.Id, out var o) || o.Version != item.UpdatedAt.UtcTicks || o.Count < BotTriggers.MaxOffers
                    || now.UtcTicks - o.At < expiry) continue;
                string? line = null;
                try
                {
                    WorkFlow.Block(store, item.Id, From,
                        $"dropped: {bot.Name} was woken for it {o.Count} times and no wake took it. Check the bot's runs (fuseraft bot show {bot.Name}) " +
                        "for why, then answer to queue it again.", bot.Escalate);
                    line = $"{item.Id} was dropped by {bot.Name} {o.Count} times: it waits on {bot.Escalate ?? "a person"} now.";
                }
                catch (ArgumentException) { }
                if (line is not null) yield return line;
            }
        }
    }

    private static string Minutes(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{(int)t.TotalMinutes}m";
}
