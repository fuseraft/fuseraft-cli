using fuseraft.Core.Bots;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotPluginTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    [Fact]
    public void WriteNotes_replaces_the_notes()
    {
        var store  = _home.Store("tidy");
        var plugin = new BotPlugin(store);
        Assert.Contains("Notes saved", plugin.WriteNotes("# Notes\n- did a thing"));
        Assert.Equal("# Notes\n- did a thing\n", store.ReadNotes());
        Assert.Contains("[ERROR]", plugin.WriteNotes(new string('x', BotPlugin.MaxNotesChars + 1)));
    }

    [Fact]
    public void AskPerson_puts_a_question_in_the_inbox()
    {
        var store  = _home.Store("tidy");
        var result = new BotPlugin(store, () => "run1").AskPerson("Merge the PR?");
        var item   = Assert.Single(store.LoadInbox());
        Assert.Equal(BotInboxKinds.Question, item.Kind);
        Assert.Equal("Merge the PR?", item.Question);
        Assert.Equal("run1", item.RunId);
        Assert.Contains(item.Id, result);
    }

    [Fact]
    public void Crew_lists_the_other_bots_and_sends_them_mail()
    {
        _home.Bot("tidy");
        _home.Bot("medic", description: "Fixes CI");
        var crew = new CrewPlugin(_home.Project, "tidy");

        var list = crew.List();
        Assert.Contains("medic: Fixes CI", list);
        Assert.DoesNotContain("tidy:", list);

        Assert.Contains("Sent to medic", crew.Send("MEDIC", "The build is red"));
        var mail = Assert.Single(BotMail.Unread(_home.Store("medic")));
        Assert.Equal("tidy", mail.Message.From);

        Assert.Contains("No bot named", crew.Send("nobody", "hi"));
        Assert.Contains("That's you", crew.Send("tidy", "hi"));
    }

    [Fact]
    public void Crew_of_one()
    {
        _home.Bot("tidy");
        Assert.Contains("only bot", new CrewPlugin(_home.Project, "tidy").List());
    }
}
