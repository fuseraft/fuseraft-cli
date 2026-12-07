using fuseraft.Cli.Bots;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotFileEditorTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    private static BotDefinition Parse(string content)
    {
        var problems = new List<string>();
        Assert.True(BotDefinitionLoader.TryParse("/p/.fuseraft/bots/ops.md", content, out var bot, problems), string.Join("; ", problems));
        return bot!;
    }

    private static string File(string frontmatter) => $"---\ndescription: d\ngoal: g\n{frontmatter}---\nWork.\n";

    [Theory]
    [InlineData("", "approvals:\n  allow: [\"shell: make\"]\n")]
    [InlineData("approvals: { allow: [write_file] }\n", "approvals: { allow: [write_file, \"shell: make\"] }\n")]
    [InlineData("approvals: { allow: [] }\n", "approvals: { allow: [\"shell: make\"] }\n")]
    [InlineData("approvals: { deny: [shell] }\n", "approvals: { allow: [\"shell: make\"], deny: [shell] }\n")]
    [InlineData("approvals:\n  allow: [write_file]  # files\n  deny: ['shell: rm']\n", "approvals:\n  allow: [write_file, \"shell: make\"]  # files\n  deny: ['shell: rm']\n")]
    [InlineData("approvals:\n  allow:\n    - write_file\n    - git_commit\n  ask: [git_push]\n", "approvals:\n  allow:\n    - write_file\n    - git_commit\n    - \"shell: make\"\n  ask: [git_push]\n")]
    [InlineData("approvals:\n    deny: [shell]\nbudget: { maxAudits: 2 }\n", "approvals:\n    allow: [\"shell: make\"]\n    deny: [shell]\nbudget: { maxAudits: 2 }\n")]
    public void A_rule_is_added_with_the_smallest_edit(string before, string after)
    {
        var bot = Parse(File(before));

        var edited = BotFileEditor.AddAllowRule(bot, File(before), "shell: make");

        Assert.Equal(File(after), edited);
        Assert.Equal([.. bot.Allow, "shell: make"], Parse(edited!).Allow);
    }

    [Fact]
    public void Quotes_in_a_rule_survive_and_windows_line_endings_are_kept()
    {
        var content = File("approvals: { allow: [write_file] }\n").Replace("\n", "\r\n");
        var bot = Parse(content);

        var edited = BotFileEditor.AddAllowRule(bot, content, "shell: echo \"hi\"");

        Assert.Contains("\r\n", edited);
        Assert.DoesNotContain("\n", edited!.Replace("\r\n", ""));
        Assert.Equal("shell: echo \"hi\"", Parse(edited).Allow[^1]);
    }

    [Theory]
    [InlineData("approvals: {\n  allow: [write_file] }\n")]
    [InlineData("approvals: &a { allow: [write_file] }\n")]
    public void A_layout_it_does_not_recognise_is_left_alone(string frontmatter)
    {
        var content = File(frontmatter);
        var problems = new List<string>();
        if (!BotDefinitionLoader.TryParse("/p/.fuseraft/bots/ops.md", content, out var bot, problems)) return;

        Assert.Null(BotFileEditor.AddAllowRule(bot!, content, "shell: make"));
    }

    [Fact]
    public void Approving_always_writes_the_rule_into_the_bot_file_and_keeps_it_enabled()
    {
        var bot   = _home.Bot("ops", "tools: ['*']\napprovals:\n  allow: [write_file]");
        var store = _home.Store("ops");
        var item  = store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Approval, Request = new("shell_command", null, null, "make build"), CreatedAt = DateTimeOffset.UtcNow });

        var resolved = BotInboxResolver.Resolve(bot, store, "approve", item.Id, null, always: true, "alice", out _);

        Assert.Equal(bot.SourcePath, resolved!.RuleAddedTo);
        var reloaded = BotDefinitionLoader.Find(_home.Project, "ops");
        Assert.Equal(["write_file", "shell: make build"], reloaded.Allow);
        Assert.Equal(BotEnablement.Enabled, store.Enablement(reloaded));
        Assert.Empty(store.LoadState().Grants);
        Assert.Contains(BotAudit.Read(store), e => e.By == "alice" && e.Detail!.Contains("added allow \"shell: make build\""));
        Assert.Equal(bot.SourcePath, store.LoadInbox().Single().RuleAddedTo);
    }

    [Fact]
    public void A_bot_file_changed_since_it_was_loaded_gets_a_grant_instead()
    {
        var bot   = _home.Bot("ops", "tools: ['*']\napprovals:\n  allow: [write_file]");
        var store = _home.Store("ops");
        var item  = store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Approval, Request = new("shell_command", null, null, "make build"), CreatedAt = DateTimeOffset.UtcNow });
        System.IO.File.WriteAllText(bot.SourcePath, System.IO.File.ReadAllText(bot.SourcePath).Replace("[write_file]", "[write_file, git_commit]"));

        var resolved = BotInboxResolver.Resolve(bot, store, "approve", item.Id, null, always: true, "alice", out _);

        Assert.Null(resolved!.RuleAddedTo);
        Assert.Equal(["shell: make build"], store.LoadState().Grants);
        Assert.Equal(["write_file", "git_commit"], BotDefinitionLoader.Find(_home.Project, "ops").Allow);
    }
}
