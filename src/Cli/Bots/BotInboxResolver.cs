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
            store.UpdateState(s =>
            {
                if (item.Always && request.SuggestedRule() is { } rule) { if (!s.Grants.Contains(rule)) s.Grants.Add(rule); }
                else s.OnceGrants.Add(request);
            });
        BotAudit.Append(store, new BotAuditEntry
        {
            At      = item.ResolvedAt ?? DateTimeOffset.UtcNow,
            Event   = item.Status switch { BotInboxStatus.Approved => BotAuditEvents.Approved, BotInboxStatus.Denied => BotAuditEvents.Denied, _ => BotAuditEvents.Answered },
            RunId   = item.RunId,
            Where   = "inbox",
            Request = item.Request,
            Rule    = item.Status == BotInboxStatus.Approved ? (item.Always ? $"always: {item.Request?.SuggestedRule()}" : "once") : null,
            By      = by,
            Detail  = item.Kind == BotInboxKinds.Question ? $"{item.Question} → {item.Answer}" : item.Answer,
        });
        return item;
    }
}
