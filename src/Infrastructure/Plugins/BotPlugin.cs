using System.ComponentModel;
using fuseraft.Core.Bots;

namespace fuseraft.Infrastructure.Plugins;

/// <summary>
/// The tools a REPL running as a bot (<c>fuseraft repl --bot</c>) always has: its own notes, which
/// carry what it knows from one wake to the next, and a way to put a question to a person without
/// stopping its other work.
/// </summary>
public sealed class BotPlugin(BotStore store, Func<string?>? currentRunId = null)
{
    internal const int MaxNotesChars = 20_000;

    [Description("Replace your notes file with new content: what you've learned, decided, done and still have to do. " +
                 "The whole file is replaced, so send all of it. It's loaded into your instructions at the start of every wake.")]
    public string WriteNotes([Description("The complete new notes, in Markdown.")] string content)
    {
        if (content.Length > MaxNotesChars)
            return $"[ERROR] The notes are {content.Length:N0} characters; keep them under {MaxNotesChars:N0}. Summarize older entries.";
        store.EnsureNotes();
        File.WriteAllText(store.NotesPath, content.TrimEnd() + "\n");
        return $"Notes saved ({content.Length:N0} characters).";
    }

    [Description("Put a question or a decision to a person through your inbox, then carry on with other work. " +
                 "The answer is given to you at a later wake. Use it instead of stopping when only part of your work needs a person.")]
    public string AskPerson([Description("The question, with what you need decided and the options you see.")] string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return "[ERROR] The question is empty.";
        var item = store.AddToInbox(new BotInboxItem
        {
            Kind      = BotInboxKinds.Question,
            Question  = question.Trim(),
            CreatedAt = DateTimeOffset.UtcNow,
            RunId     = currentRunId?.Invoke(),
        });
        return $"Asked (inbox item {item.Id}). Carry on with work that doesn't depend on the answer.";
    }
}

/// <summary>The bots of the same project, for a bot to hand work to: <c>crew_list</c> and <c>crew_send</c>.</summary>
public sealed class CrewPlugin(string projectRoot, string self)
{
    [Description("List the other bots in this project's crew: their names, what each is for, and their goals.")]
    public string List()
    {
        var bots = BotDefinitionLoader.LoadAll(projectRoot).Bots.Where(b => b.Name != self).ToList();
        if (bots.Count == 0) return "You are the only bot in this crew.";
        return string.Join("\n", bots.Select(b => $"- {b.Name}: {b.Description} (goal: {b.Goal})"));
    }

    [Description("Send a message to another bot in the crew: work to pick up, a finding, or an answer. " +
                 "It's delivered at that bot's next wake, and wakes it when it has a mail trigger.")]
    public string Send(
        [Description("The bot's name, from crew_list.")] string bot,
        [Description("The message: self-contained, since the other bot can't see your conversation.")] string message)
    {
        var target = BotDefinitionLoader.LoadAll(projectRoot).Bots
            .FirstOrDefault(b => b.Name.Equals(bot, StringComparison.OrdinalIgnoreCase));
        if (target is null) return $"[ERROR] No bot named '{bot}'. Call crew_list for the crew.";
        if (target.Name == self) return "[ERROR] That's you. Write it in your notes instead.";
        try
        {
            var sent = BotMail.Send(new BotStore(projectRoot, target.Name), self, message);
            return $"Sent to {target.Name} (message {sent.Id}).";
        }
        catch (ArgumentException ex)
        {
            return $"[ERROR] {ex.Message}";
        }
    }
}
