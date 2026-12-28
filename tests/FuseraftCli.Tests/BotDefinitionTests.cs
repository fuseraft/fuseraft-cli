using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotDefinitionTests
{
    private static (BotDefinition? Bot, List<string> Problems) Parse(string frontmatter, string body = "Do the work.", string path = "/p/.fuseraft/bots/medic.md")
    {
        var problems = new List<string>();
        BotDefinitionLoader.TryParse(path, $"---\n{frontmatter}\n---\n{body}\n", out var bot, problems);
        return (bot, problems);
    }

    [Fact]
    public void Full_file_parses()
    {
        var (bot, problems) = Parse("""
            description: Keeps main green
            goal: main's CI passes
            model: claude-sonnet-5-5
            tools: ['*']
            triggers:
              - cron: "0 9 * * 1-5"
                message: Morning check
              - event: ciFailed
                branch: main
              - event: issueOpened
                label: bug
              - event: mail
            approvals:
              allow: [write_file, "shell: dotnet test"]
            budget: { maxWakesPerDay: 12, maxAudits: 3, maxMinutes: 20 }
            workspace: worktree
            timezone: UTC
            """);

        Assert.Empty(problems);
        Assert.NotNull(bot);
        Assert.Equal("medic", bot.Name);
        Assert.True(bot.AllTools);
        Assert.Equal(4, bot.Triggers.Count);
        Assert.Equal("Morning check", bot.Triggers[0].Message);
        Assert.Equal("main", bot.Triggers[1].Branch);
        Assert.Equal("bug", bot.Triggers[2].Label);
        Assert.Equal(new BotBudget(12, 3, 20, BotBudget.Default.MaxTokens, BotBudget.Default.MaxTokensPerDay), bot.Budget);
        Assert.Equal(BotWorkspace.Worktree, bot.Workspace);
        Assert.Equal(["write_file", "shell: dotnet test"], bot.Allow);
        Assert.Equal("Do the work.", bot.Instructions);
    }

    [Fact]
    public void Defaults_when_optional_fields_are_missing()
    {
        var (bot, problems) = Parse("description: d\ngoal: g");
        Assert.Empty(problems);
        Assert.Null(bot!.Tools);
        Assert.Empty(bot.Triggers);
        Assert.Empty(bot.Allow);
        Assert.Equal(BotBudget.Default, bot.Budget);
        Assert.Equal(BotWorkspace.Shared, bot.Workspace);
    }

    [Theory]
    [InlineData("goal: g", "'description' is required")]
    [InlineData("description: d", "'goal' is required")]
    [InlineData("description: d\ngoal: g\nbudegt: { maxAudits: 2 }", "unknown field 'budegt'")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - cron: nope", "not a 5-field cron")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: deployFailed", "unknown event 'deployFailed'")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - cron: '0 9 * * *'\n    event: mail", "exactly one of 'cron' and 'event'")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: mail\n    branch: main", "'branch' applies only")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: mail\n  - event: mail", "listed twice")]
    [InlineData("description: d\ngoal: g\napprovals: { allow: ['shell: make && rm -rf /'] }", "is not a rule")]
    [InlineData("description: d\ngoal: g\napprovals: { never: [git_push] }", "unknown field 'never'")]
    [InlineData("description: d\ngoal: g\nbudget: { maxWakesPerDay: 0 }", "budget.maxWakesPerDay")]
    [InlineData("description: d\ngoal: g\nworkspace: sandbox", "'shared' or 'worktree'")]
    [InlineData("description: d\ngoal: g\ntimezone: Mars/Olympus", "not a known time zone")]
    [InlineData("description: d\ngoal: g\nDescription: e", "written twice")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: poll", "needs 'command'")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: mail\n    command: ls", "'command' applies only")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: ciFailed\n    forge: bitbucket", "forge 'bitbucket'")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - event: mail\n    queue: builder", "'queue' applies only")]
    [InlineData("description: d\ngoal: g\ntriggers:\n  - cron: '0 9 * * *'\n    queue: builder", "apply only to events")]
    [InlineData("description: d\ngoal: g\nescalate: 'two words'", "escalate 'two words'")]
    [InlineData("description: d\ngoal: g\nbudget: { maxItemMinutes: 1 }", "budget.maxItemMinutes")]
    [InlineData("description: d\ngoal: g\nbudget: { maxParallel: 2 }\ntriggers:\n  - event: work", "needs 'workspace: worktree'")]
    [InlineData("description: d\ngoal: g\nworkspace: worktree\nbudget: { maxParallel: 2 }", "applies to a bot with a 'work' trigger")]
    [InlineData("description: d\ngoal: g\nbudget: { maxParallel: 9 }", "budget.maxParallel")]
    public void Invalid_files_are_errors(string frontmatter, string expected)
    {
        var (bot, problems) = Parse(frontmatter);
        Assert.Null(bot);
        Assert.Contains(problems, p => p.Contains(expected));
    }

    [Fact]
    public void Poll_forge_and_queue_fields_are_part_of_the_trigger_and_the_fingerprint()
    {
        var (bot, problems) = Parse("description: d\ngoal: g\nescalate: owner\ntriggers:\n  - event: poll\n    command: ./tickets.sh\n    queue: builder\n  - event: issueOpened\n    forge: GitLab");
        Assert.Empty(problems);
        Assert.Equal("./tickets.sh", bot!.Triggers[0].Command);
        Assert.Equal("builder", bot.Triggers[0].Queue);
        Assert.Equal(BotForges.GitLab, bot.Triggers[1].Forge);
        Assert.Equal("a new issue on GitLab", bot.Triggers[1].Describe());
        Assert.Equal("owner", bot.Escalate);

        var (github, _) = Parse("description: d\ngoal: g\ntriggers:\n  - event: issueOpened\n    forge: github");
        var (plain, _)  = Parse("description: d\ngoal: g\ntriggers:\n  - event: issueOpened");
        Assert.Equal(plain!.Triggers[0].Key, github!.Triggers[0].Key);
        var (other, _) = Parse("description: d\ngoal: g\nescalate: owner\ntriggers:\n  - event: poll\n    command: ./other.sh\n    queue: builder\n  - event: issueOpened\n    forge: GitLab");
        Assert.NotEqual(bot.Fingerprint(), other!.Fingerprint());
    }

    [Fact]
    public void Empty_body_is_an_error()
    {
        var (bot, problems) = Parse("description: d\ngoal: g", body: "  ");
        Assert.Null(bot);
        Assert.Contains(problems, p => p.Contains("body is empty"));
    }

    [Fact]
    public void Bad_name_is_an_error()
    {
        var (bot, problems) = Parse("description: d\ngoal: g", path: "/p/.fuseraft/bots/CI Medic.md");
        Assert.Null(bot);
        Assert.Contains(problems, p => p.Contains("must be lowercase"));
    }

    [Fact]
    public void LoadAll_and_Find_read_the_bots_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "fuseraft-bots-" + Guid.NewGuid().ToString("N")[..8]);
        var dir  = BotDefinitionLoader.Directory(root);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "good.md"), "---\ndescription: d\ngoal: g\n---\nWork.\n");
            File.WriteAllText(Path.Combine(dir, "bad.md"), "---\ndescription: d\n---\nWork.\n");
            File.WriteAllText(Path.Combine(dir, "README.md"), "Not a bot.");

            var load = BotDefinitionLoader.LoadAll(root);
            Assert.Equal(["good"], load.Bots.Select(b => b.Name));
            Assert.Contains(load.Problems, p => p.Contains("bad.md") && p.Contains("'goal' is required"));

            Assert.Equal("good", BotDefinitionLoader.Find(root, "GOOD").Name);
            Assert.Contains("'goal' is required", Assert.Throws<InvalidOperationException>(() => BotDefinitionLoader.Find(root, "bad")).Message);
            Assert.Contains("bots: good", Assert.Throws<InvalidOperationException>(() => BotDefinitionLoader.Find(root, "missing")).Message);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Trigger_descriptions_and_keys()
    {
        var cron = new BotTrigger("0 9 * * *", null, null, null, null);
        var ci   = new BotTrigger(null, BotEvents.CiFailed, null, "main", null);
        Assert.Equal("schedule '0 9 * * *'", cron.Describe());
        Assert.Equal("a failed CI run on main", ci.Describe());
        Assert.NotEqual(cron.Key, ci.Key);
    }

    [Fact]
    public void Token_budgets_are_read_with_underscores_and_checked_against_each_other()
    {
        var (bot, problems) = Parse("description: d\ngoal: g\nbudget: { maxTokens: 2_000_000, maxTokensPerDay: 9000000 }");
        Assert.Empty(problems);
        Assert.Equal(2_000_000, bot!.Budget.MaxTokens);
        Assert.Equal(9_000_000, bot.Budget.MaxTokensPerDay);

        var (_, low) = Parse("description: d\ngoal: g\nbudget: { maxTokens: 2000000, maxTokensPerDay: 1000000 }");
        Assert.Contains(low, p => p.Contains("maxTokensPerDay") && p.Contains("less than"));

        var (raised, none) = Parse("description: d\ngoal: g\nbudget: { maxTokens: 50000000 }");
        Assert.Empty(none);
        Assert.Equal(50_000_000, raised!.Budget.MaxTokensPerDay);
    }

    [Fact]
    public void The_fingerprint_covers_what_the_bot_may_do_and_not_its_wording()
    {
        string Print(string fm, string body = "Do the work.") => Parse(fm, body).Bot!.Fingerprint();
        var basis = Print("description: d\ngoal: g\ntools: ['*']");

        Assert.Equal(basis, Print("description: other\ngoal: another\ntools: ['*']", "Different instructions."));
        Assert.NotEqual(basis, Print("description: d\ngoal: g\ntools: ['*']\napprovals: { allow: [shell] }"));
        Assert.NotEqual(basis, Print("description: d\ngoal: g\ntools: [read_file]"));
        Assert.NotEqual(basis, Print("description: d\ngoal: g\ntools: ['*']\nmodel: other"));
        Assert.NotEqual(basis, Print("description: d\ngoal: g\ntools: ['*']\ntriggers: [{ cron: '0 9 * * *' }]"));
        Assert.NotEqual(basis, Print("description: d\ngoal: g\ntools: ['*']\nworkspace: worktree"));
        Assert.NotEqual(basis, Print("description: d\ngoal: g\ntools: ['*']\nbudget: { maxTokens: 20000 }"));
    }

    [Fact]
    public void Personal_bots_load_from_the_fuseraft_home_alongside_the_projects()
    {
        using var home = new BotTestHome();
        home.Bot("medic");
        var personal = BotDefinitionLoader.PersonalDirectory(home.Project);
        Directory.CreateDirectory(personal);
        File.WriteAllText(Path.Combine(personal, "helper.md"), "---\ndescription: d\ngoal: g\n---\nHelp.\n");

        var load = BotDefinitionLoader.LoadAll(home.Project);

        Assert.Equal(["medic", "helper"], load.Bots.Select(b => b.Name));
        Assert.False(load.Bots[0].Personal);
        Assert.True(load.Bots[1].Personal);
        Assert.Empty(load.Problems);
        Assert.StartsWith(Path.GetFullPath(Environment.GetEnvironmentVariable(fuseraft.Core.FuseraftPaths.HomeOverrideEnvVar)!), personal);
    }

    [Fact]
    public void A_personal_bot_cannot_share_a_name_with_the_projects()
    {
        using var home = new BotTestHome();
        home.Bot("medic");
        var personal = BotDefinitionLoader.PersonalDirectory(home.Project);
        Directory.CreateDirectory(personal);
        File.WriteAllText(Path.Combine(personal, "medic.md"), "---\ndescription: mine\ngoal: g\n---\nMine.\n");

        var load = BotDefinitionLoader.LoadAll(home.Project);

        Assert.False(Assert.Single(load.Bots).Personal);
        Assert.Contains("rename this personal one", Assert.Single(load.Problems));
    }

    [Fact]
    public void Teams_are_read_from_the_project_and_their_content_is_part_of_the_fingerprint()
    {
        var root = Path.Combine(Path.GetTempPath(), "fuseraft-bot-teams-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var config = Path.Combine(root, ".fuseraft", "config");
            Directory.CreateDirectory(Path.Combine(config, "agents"));
            File.WriteAllText(Path.Combine(config, "swe.yaml"), "team:\n  agents:\n    Builder: agents/builder.md\n");
            File.WriteAllText(Path.Combine(config, "agents", "builder.md"), "---\nmodel: a\n---\nBuild.\n");
            var path = Path.Combine(root, ".fuseraft", "bots", "medic.md");
            const string fm = "description: d\ngoal: g\nteams: [.fuseraft/config/swe.yaml]\nbudget: { maxTeamMinutes: 45 }";

            var (bot, problems) = Parse(fm, path: path);
            Assert.Empty(problems);
            var team = Assert.Single(bot!.Teams);
            Assert.Equal(("swe", Path.Combine(config, "swe.yaml")), (team.Name, team.Path));
            Assert.Equal(45, bot.Budget.MaxTeamMinutes);
            Assert.Same(team, bot.FindTeam("SWE"));
            Assert.Same(team, bot.FindTeam(".fuseraft/config/swe.yaml"));

            var before = bot.Fingerprint();
            File.WriteAllText(Path.Combine(config, "agents", "builder.md"), "---\nmodel: b\n---\nBuild.\n");
            var agentEdited = Parse(fm, path: path).Bot!.Fingerprint();
            File.AppendAllText(Path.Combine(config, "swe.yaml"), "  mcpServers: {}\n");
            var teamEdited = Parse(fm, path: path).Bot!.Fingerprint();
            Assert.Equal(3, new[] { before, agentEdited, teamEdited }.Distinct().Count());
        }
        finally { BotTestHome.Delete(root); }
    }

    [Theory]
    [InlineData("teams: swe.yaml", "'teams' must be a list")]
    [InlineData("teams: [swe.md]", "must be a team file")]
    [InlineData("teams: [a/swe.yaml, b/swe.yml]", "two team files are named 'swe'")]
    [InlineData("budget: { maxTeamMinutes: 30 }", "applies only to a bot with teams")]
    [InlineData("teams: [x.yaml]\nbudget: { maxTeamMinutes: 0 }", "budget.maxTeamMinutes '0'")]
    public void Malformed_teams_are_errors(string fm, string error)
    {
        var (bot, problems) = Parse($"description: d\ngoal: g\n{fm}", path: "/elsewhere/medic.md");
        Assert.Null(bot);
        Assert.Contains(problems, p => p.Contains(error));
    }

    [Fact]
    public void A_team_file_that_isnt_there_is_an_error()
    {
        var (bot, problems) = Parse("description: d\ngoal: g\nteams: [.fuseraft/config/nope.yaml]", path: "/nowhere-at-all/.fuseraft/bots/medic.md");
        Assert.Null(bot);
        Assert.Contains(problems, p => p.Contains("doesn't exist"));
    }

    [Theory]
    [InlineData("version: 1\nteam: T\nagents:\n  Greeter: agents/greeter.md\n")]
    [InlineData("team:\n  agents:\n    Greeter: agents/greeter.md\n")]
    public void TeamDigest_ChangesWhenAnAgentFileTheTeamNamesChanges(string team)
    {
        var dir = Directory.CreateTempSubdirectory("fuseraft-digest-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "agents"));
            var path = Path.Combine(dir, "team.yaml");
            File.WriteAllText(path, team);
            File.WriteAllText(Path.Combine(dir, "agents", "greeter.md"), "Say hello.");
            var before = BotDefinitionLoader.TeamDigest(path);

            File.WriteAllText(Path.Combine(dir, "agents", "greeter.md"), "Say hello in French.");

            Assert.NotNull(before);
            Assert.NotEqual(before, BotDefinitionLoader.TeamDigest(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void TeamDigest_IsStable_AndNullForAMissingFile()
    {
        var dir = Directory.CreateTempSubdirectory("fuseraft-digest-").FullName;
        try
        {
            var path = Path.Combine(dir, "team.yaml");
            File.WriteAllText(path, "version: 1\nteam: T\nagents:\n  A:\n    role: r\n");

            Assert.Equal(BotDefinitionLoader.TeamDigest(path), BotDefinitionLoader.TeamDigest(path));
            Assert.Null(BotDefinitionLoader.TeamDigest(Path.Combine(dir, "missing.yaml")));
        }
        finally { Directory.Delete(dir, true); }
    }
}
