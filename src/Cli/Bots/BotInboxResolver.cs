using fuseraft.Core.Bots;

namespace fuseraft.Cli.Bots;

/// <summary>Resolves one inbox item, for <c>bot approve|deny|answer</c> and a daemon's dashboard alike.</summary>
internal static class BotInboxResolver
{
    /// <summary>
    /// <paramref name="verb"/> is approve, deny or answer. Returns the resolved item, or null with <paramref name="error"/>
    /// saying why not. An approval is granted too: once, or as a rule with <paramref name="always"/>. <paramref name="by"/> is
    /// recorded as who resolved it.
    /// </summary>
    public static BotInboxItem? Resolve(BotDefinition bot, BotStore store, string verb, string id, string? text, bool always,
        string by, out string? error)
    {
        string? problem = null;
        var item = store.UpdateInbox(items =>
        {
            var found = items.FirstOrDefault(i => i.Id == id.Trim());
            if (found is null) { problem = $"{bot.Name} has no inbox item '{id}'."; return null; }
            if (found.Status != BotInboxStatus.Pending) { problem = $"Item {found.Id} is already {found.Status}."; return null; }

            switch (verb)
            {
                case not ("approve" or "deny" or "answer"):
                    problem = $"'{verb}' isn't approve, deny or answer.";
                    return null;
                case "approve" when found.Kind != BotInboxKinds.Approval:
                    problem = $"Item {found.Id} is a question: answer it with fuseraft bot answer.";
                    return null;
                case "answer" when found.Kind != BotInboxKinds.Question:
                    problem = $"Item {found.Id} is an approval: approve or deny it.";
                    return null;
                case "answer" when string.IsNullOrWhiteSpace(text):
                    problem = "Give the answer: fuseraft bot answer <bot> <id> \"…\"";
                    return null;
            }

            found.Status     = verb switch { "approve" => BotInboxStatus.Approved, "deny" => BotInboxStatus.Denied, _ => BotInboxStatus.Answered };
            found.Answer     = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            found.Always     = verb == "approve" && always && Commands.Bot.WireBotInboxItem.RuleFor(bot, found.Request) is not null;
            found.ResolvedAt = DateTimeOffset.UtcNow;
            found.ResolvedBy = by;
            return found;
        });
        error = problem;
        if (item is null) return null;

        if (item.Status == BotInboxStatus.Approved && item.Request is { } request)
        {
            if (item.Always && request.SuggestedRule() is { } rule && AddToFile(bot, store, rule, by) is { } file)
            {
                item.RuleAddedTo = file;
                store.UpdateInbox(items => { if (items.FirstOrDefault(i => i.Id == item.Id) is { } i) i.RuleAddedTo = file; return 0; });
            }
            else
                store.UpdateState(s =>
                {
                    if (item.Always && request.SuggestedRule() is { } granted) { if (!s.Grants.Contains(granted)) s.Grants.Add(granted); }
                    else s.OnceGrants.Add(request);
                });
        }
        BotAudit.Append(store, new BotAuditEntry
        {
            At      = item.ResolvedAt ?? DateTimeOffset.UtcNow,
            Event   = item.Status switch { BotInboxStatus.Approved => BotAuditEvents.Approved, BotInboxStatus.Denied => BotAuditEvents.Denied, _ => BotAuditEvents.Answered },
            RunId   = item.RunId,
            Where   = "inbox",
            Request = item.Request,
            Rule    = item.Status == BotInboxStatus.Approved
                ? (item.Always ? $"always: {item.Request?.SuggestedRule()}{(item.RuleAddedTo is null ? " (a grant on this machine)" : " (added to the bot file)")}" : "once")
                : null,
            By      = by,
            Detail  = item.Kind == BotInboxKinds.Question ? $"{item.Question} → {item.Answer}" : item.Answer,
        });
        return item;
    }

    /// <summary>
    /// Writes an "always" rule into the bot's file, where it's reviewed and committed like any other change to what the bot
    /// may do. A bot that was enabled stays enabled, since that rule, which a person just approved, is the only change.
    /// Returns the file, or null when it couldn't be edited safely and the rule should be a grant instead.
    /// </summary>
    private static string? AddToFile(BotDefinition bot, BotStore store, string rule, string by)
    {
        try
        {
            if (!File.Exists(bot.SourcePath)) return null;
            // Null too when the file was changed since the bot was loaded: the edit must leave the loaded bot plus the rule.
            if (BotFileEditor.AddAllowRule(bot, File.ReadAllText(bot.SourcePath), rule) is not { } edited) return null;

            var wasEnabled = store.Enablement(bot) == BotEnablement.Enabled;
            BotStore.WriteAtomic(bot.SourcePath, edited);
            var after = bot with { Allow = [.. bot.Allow, rule] };
            if (wasEnabled) store.UpdateState(s => s.EnabledFingerprint = after.Fingerprint());
            BotAudit.Append(store, new BotAuditEntry
            {
                At = DateTimeOffset.UtcNow, Event = BotAuditEvents.Enabled, Where = "inbox", By = by,
                Detail = $"added allow \"{rule}\" to {bot.SourcePath}{(wasEnabled ? "; still enabled" : "")}",
            });
            return bot.SourcePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
