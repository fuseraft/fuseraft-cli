using fuseraft.Cli.Team;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class OrgPolicyTests : IDisposable
{
    private readonly BotTestHome _home = new();
    private readonly string _policy = Path.Combine(Path.GetTempPath(), "fuseraft-policy-" + Guid.NewGuid().ToString("N")[..8] + ".yaml");

    public void Dispose()
    {
        OrgPolicy.PathForTests.Value = null;
        try { File.Delete(_policy); } catch (IOException) { }
        _home.Dispose();
    }

    private void Policy(string yaml)
    {
        File.WriteAllText(_policy, yaml);
        File.SetLastWriteTimeUtc(_policy, DateTime.UtcNow.AddSeconds(Random.Shared.Next(1, 100_000)));
        OrgPolicy.PathForTests.Value = _policy;
    }

    private static BotApprovalRequest Shell(string command) => new("shell_command", null, null, command);

    [Fact]
    public void Its_deny_and_ask_rules_hold_whatever_a_bot_allows()
    {
        var bot = _home.Bot("builder", "approvals: { allow: [shell] }");
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(bot, new BotState(), Shell("terraform destroy")).Verdict);

        Policy("version: 1\nbots:\n  deny: ['shell: terraform destroy']\n  ask: ['shell: gh release']\n  approvers: { 'shell: gh release': [owner] }\n");
        var refused = BotPolicy.Judge(bot, new BotState(), Shell("terraform destroy -auto-approve"));
        Assert.Equal(BotVerdict.Refuse, refused.Verdict);
        Assert.Contains("organization policy deny", refused.Rule);
        Assert.Equal(BotVerdict.Inbox, BotPolicy.Judge(bot, new BotState(), Shell("gh release create v1")).Verdict);
        Assert.Equal(["owner"], bot.ApproversFor(Shell("gh release create v1")));
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(bot, new BotState(), Shell("dotnet test")).Verdict);
    }

    [Fact]
    public void Without_allowAnyShell_a_bot_allows_commands_only_by_prefix()
    {
        Policy("bots:\n  allowAnyShell: false\n");
        var any    = _home.Bot("any", "approvals: { allow: [shell] }");
        var prefix = _home.Bot("prefix", "approvals: { allow: ['shell: dotnet test'] }");
        Assert.Equal(BotVerdict.Inbox, BotPolicy.Judge(any, new BotState(), Shell("dotnet test")).Verdict);
        Assert.Equal(BotVerdict.Allow, BotPolicy.Judge(prefix, new BotState(), Shell("dotnet test")).Verdict);
    }

    [Fact]
    public void Its_budget_is_a_ceiling_that_doesnt_turn_enabled_bots_off()
    {
        var before = _home.Bot("builder", "budget: { maxTokens: 2000000, maxWakesPerDay: 10 }");
        Policy("bots:\n  budget: { maxTokens: 1_000_000, maxWakesPerDay: 50 }\n");
        var path = Path.Combine(BotDefinitionLoader.Directory(_home.Project), "builder.md");
        Assert.True(BotDefinitionLoader.TryLoad(path, out var after, []));
        Assert.Equal(1_000_000, after!.Budget.MaxTokens);
        Assert.Equal(10, after.Budget.MaxWakesPerDay);
        Assert.Equal(before.Fingerprint(), after.Fingerprint());
    }

    [Fact]
    public void A_policy_that_doesnt_load_stops_bots_rather_than_letting_them_run_without_it()
    {
        var bot = _home.Bot("builder", "approvals: { allow: [shell] }");
        Policy("bots:\n  deny: ['shell: rm -rf']\n  allow: [shell]\n");
        Assert.Contains("unknown field 'bots.allow'", OrgPolicy.Problem());
        Assert.Equal(BotVerdict.Refuse, BotPolicy.Judge(bot, new BotState(), Shell("ls")).Verdict);
        Assert.Contains("doesn't load", fuseraft.Cli.Bots.BotWaker.NotEnabledReason(bot, _home.Store("builder")));
    }

    [Theory]
    [InlineData("version: 2", "version 2")]
    [InlineData("bots:\n  deny: ['shell: a && b']", "is not a rule")]
    [InlineData("bots:\n  approvers: { 'shell: gh': [owner] }", "isn't one of bots.ask")]
    [InlineData("bots:\n  budget: { maxTokens: 0 }", "bots.budget.maxTokens")]
    [InlineData("bots:\n  allowAnyShell: maybe", "true or false")]
    [InlineData("teams:\n  requires: [x]", "unknown field 'teams.requires'")]
    public void Invalid_policies_are_errors(string yaml, string expected)
    {
        var problems = new List<string>();
        Assert.Null(OrgPolicy.Parse("p.yaml", yaml, problems));
        Assert.Contains(expected, string.Join("\n", problems));
    }

    [Fact]
    public void Every_teams_handoff_to_end_must_check_its_gates()
    {
        var team = Path.Combine(_home.Project, "team.yaml");
        File.WriteAllText(team, """
            team: T
            agents:
              Builder:
                instructions: Build it.
            flow:
              start: Builder
              steps:
                Builder:
                  - to: end
                    requires: [anyFileWritten]
            """);
        TeamCompiler.Compile(TeamConfigLoader.Load(team));

        Policy("teams:\n  endRequires: [anyFileWritten, commandSucceeded]\n");
        var ex = Assert.Throws<TeamConfigException>(() => TeamCompiler.Compile(TeamConfigLoader.Load(team)));
        Assert.Contains("add commandSucceeded", ex.Message);

        File.WriteAllText(team, File.ReadAllText(team).Replace("[anyFileWritten]", "[anyFileWritten, { commandSucceeded: dotnet test }]"));
        TeamCompiler.Compile(TeamConfigLoader.Load(team));
    }
}
