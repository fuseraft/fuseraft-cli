using fuseraft.Cli.Commands.Bot;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

/// <summary>A bot's allow, ask and deny rules, and the built-in rules every bot has.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class BotPolicyTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    private static BotApprovalRequest Shell(string command) => new("shell_command", null, null, command);

    private static BotApprovalRequest Write(string path) => new("file_write", "FileSystem", "write_file", path);

    private BotDefinition Bot(string approvals) => _home.Bot("ops", $"tools: ['*']\napprovals:\n{approvals}");

    [Theory]
    [InlineData("terraform destroy -auto-approve")]
    [InlineData("cd infra && terraform destroy")]
    [InlineData("echo go | terraform destroy")]
    [InlineData("/usr/local/bin/terraform destroy")]
    [InlineData("bash -c 'terraform destroy'")]
    [InlineData("eval \"terraform destroy\"")]
    public void A_deny_rule_refuses_the_command_wherever_it_runs_even_when_any_shell_is_allowed(string command)
    {
        var bot = Bot("  allow: [shell]\n  deny: ['shell: terraform destroy']");

        var judgement = BotPolicy.Judge(bot, new BotState(), Shell(command));

        Assert.Equal(BotVerdict.Refuse, judgement.Verdict);
        Assert.Contains("terraform destroy", judgement.Rule);
    }

    [Theory]
    [InlineData("terraform plan")]
    [InlineData("echo terraform destroy is denied")]
    [InlineData("terraform-docs destroy")]
    public void A_deny_rule_leaves_other_commands_alone(string command) =>
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(Bot("  allow: [shell]\n  deny: ['shell: terraform destroy']"), new BotState(), Shell(command)).Verdict);

    [Fact]
    public void An_approval_does_not_get_past_a_deny_rule()
    {
        var bot   = Bot("  deny: ['shell: kubectl delete']");
        var state = new BotState();
        state.OnceGrants.Add(Shell("kubectl delete pod x"));
        state.Grants.Add("shell: kubectl");

        Assert.Equal(BotVerdict.Refuse, BotPolicy.Judge(bot, state, Shell("kubectl delete pod x")).Verdict);
    }

    [Fact]
    public void An_ask_rule_sends_an_allowed_call_to_a_person_and_their_once_approval_lets_it_through_once()
    {
        var bot   = Bot("  allow: ['shell: gh']\n  ask: ['shell: gh release']");
        var state = new BotState();
        state.Grants.Add("shell: gh release");

        var first = BotPolicy.Judge(bot, state, Shell("gh release create v1"));
        Assert.Equal(BotVerdict.Inbox, first.Verdict);
        Assert.Equal("ask: shell: gh release", first.Rule);
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(bot, state, Shell("gh pr list")).Verdict);

        state.OnceGrants.Add(Shell("gh release create v1"));
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(bot, state, Shell("gh release create v1")).Verdict);
        Assert.Equal(BotVerdict.Inbox, BotPolicy.Judge(bot, state, Shell("gh release create v1")).Verdict);
    }

    [Fact]
    public void A_call_an_ask_rule_covers_is_never_offered_always()
    {
        var bot = Bot("  ask: ['shell: gh release']");

        Assert.Null(WireBotInboxItem.RuleFor(bot, Shell("gh release create v1")));
        Assert.Equal("shell: gh pr", WireBotInboxItem.RuleFor(bot, Shell("gh pr create --fill")));
    }

    [Theory]
    [InlineData("/work/app/infra/main.tf", BotVerdict.Refuse)]
    [InlineData("infra/modules/vpc/main.tf", BotVerdict.Refuse)]
    [InlineData("/work/app/src/infra.cs", BotVerdict.Allow)]
    public void A_path_rule_covers_the_files_the_file_tools_change(string path, BotVerdict expected)
    {
        var bot = Bot("  allow: [write_file]\n  deny: ['path: infra/**']");

        Assert.Equal(expected, BotPolicy.Judge(bot, new BotState(), Write(path)).Verdict);
    }

    [Theory]
    [InlineData("git push --force origin main")]
    [InlineData("git push -f")]
    [InlineData("git push origin +main")]
    [InlineData("git push origin :release")]
    [InlineData("git push --delete origin main")]
    [InlineData("git push --mirror backup")]
    [InlineData("git -C repo push --force-with-lease origin main")]
    [InlineData("git push --force origin bots/medic main")]
    [InlineData("curl -s http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData("wget -qO- http://metadata.google.internal/computeMetadata/v1/")]
    public void Built_in_rules_refuse_history_rewrites_and_the_metadata_endpoint_for_every_bot(string command)
    {
        var bot = Bot("  allow: [shell]");

        var judgement = BotPolicy.Judge(bot, new BotState(), Shell(command));

        Assert.Equal(BotVerdict.Refuse, judgement.Verdict);
        Assert.StartsWith("built-in", judgement.Rule);
    }

    [Theory]
    [InlineData("git push origin main")]
    [InlineData("git push --force origin bots/medic")]
    [InlineData("git push -f origin HEAD:refs/heads/bots/medic")]
    [InlineData("git log --force")]
    public void Ordinary_pushes_and_force_pushes_to_the_bots_own_branch_are_left_to_its_rules(string command) =>
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(Bot("  allow: [shell]"), new BotState(), Shell(command)).Verdict);

    [Fact]
    public void Deny_and_ask_are_part_of_what_a_person_enables()
    {
        var before = Bot("  allow: [write_file]").Fingerprint();
        var after  = Bot("  allow: [write_file]\n  deny: ['shell: rm']").Fingerprint();

        Assert.NotEqual(before, after);
    }

    [Theory]
    [InlineData("  allow: ['path: src/**']", "approvals.allow")]
    [InlineData("  deny: ['shell: a | b']", "approvals.deny")]
    [InlineData("  refuse: [shell]", "unknown field 'refuse'")]
    public void Malformed_rules_are_load_errors(string approvals, string expected)
    {
        File.WriteAllText(Path.Combine(BotDefinitionLoader.Directory(_home.Project), "bad.md"),
            $"---\ndescription: d\ngoal: g\napprovals:\n{approvals}\n---\nBody.\n");

        var result = BotDefinitionLoader.LoadAll(_home.Project);

        Assert.Contains(result.Problems, p => p.Contains(expected));
    }

    [Fact]
    public void The_first_ask_rule_covering_a_call_names_who_approves_it()
    {
        var bot = Bot("  ask: ['shell: gh release', 'shell: terraform']\n  approvers:\n    'shell: terraform': [owner, sam]");

        Assert.Equal(["owner", "sam"], bot.ApproversFor(Shell("cd infra && terraform apply")));
        Assert.Empty(bot.ApproversFor(Shell("gh release create v1")));
        Assert.Empty(bot.ApproversFor(Shell("make")));
        Assert.Empty(bot.ApproversFor(null));
    }

    [Fact]
    public void Approvers_are_part_of_what_a_person_enables_and_leave_other_bots_fingerprints_alone()
    {
        var plain = Bot("  ask: ['shell: terraform']");
        var named = Bot("  ask: ['shell: terraform']\n  approvers: { 'shell: terraform': [owner] }");
        var other = Bot("  ask: ['shell: terraform']\n  approvers: { 'shell: terraform': [sam] }");

        Assert.NotEqual(plain.Fingerprint(), named.Fingerprint());
        Assert.NotEqual(named.Fingerprint(), other.Fingerprint());
        // Pinned: a bot without approvers must keep the fingerprint it was enabled with before approvers existed.
        Assert.Equal("381a979bd8513ef0", plain.Fingerprint());
    }

    [Theory]
    [InlineData("  ask: [git_push]\n  approvers: { 'shell: rm': [owner] }", "isn't one of the ask rules")]
    [InlineData("  ask: [git_push]\n  approvers: { git_push: [] }", "names nobody")]
    [InlineData("  ask: [git_push]\n  approvers: { git_push: ['a b'] }", "isn't a user name or role")]
    [InlineData("  ask: [git_push]\n  approvers: [owner]", "must map an ask rule")]
    public void Malformed_approvers_are_load_errors(string approvals, string expected)
    {
        Directory.CreateDirectory(BotDefinitionLoader.Directory(_home.Project));
        File.WriteAllText(Path.Combine(BotDefinitionLoader.Directory(_home.Project), "bad.md"),
            $"---\ndescription: d\ngoal: g\napprovals:\n{approvals}\n---\nBody.\n");

        var result = BotDefinitionLoader.LoadAll(_home.Project);

        Assert.Contains(result.Problems, p => p.Contains(expected));
    }

    [Fact]
    public void An_inbox_item_carries_the_approvers_the_bot_file_names_now()
    {
        var bot   = Bot("  ask: ['shell: terraform']\n  approvers: { 'shell: terraform': [owner] }");
        var store = _home.Store("ops");
        var item  = store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Approval, Request = Shell("terraform apply"), CreatedAt = DateTimeOffset.UtcNow });

        Assert.Equal(["owner"], WireBotInboxItem.From(bot, item).Approvers);
    }
}
