using Microsoft.Extensions.AI;
using fuseraft.Cli.Commands.Repl;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class ReplBotModeTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => "ok", name);

    private static Dictionary<string, List<AIFunction>> Categories() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["FileSystem"] = [Tool("read_file"), Tool("write_file"), Tool("patch_file")],
        ["Shell"]      = [Tool("shell_run")],
        ["Git"]        = [Tool("git_status"), Tool("git_commit")],
        ["Extended"]   = [Tool("delete_file")],
        ["Todo"]       = [Tool("todo_write")],
        ["Bot"]        = [Tool("bot_write_notes")],
        ["Crew"]       = [Tool("crew_send")],
        ["Work"]       = [Tool("work_take")],
    };

    private ReplBotMode Load(string name)
    {
        var mode = ReplBotMode.Load(name, _home.Project, out var error);
        Assert.True(mode is not null, error);
        return mode;
    }

    private static HashSet<string> Active(Dictionary<string, List<AIFunction>> cats, HashSet<string> offCats, HashSet<string> offTools) =>
        [.. cats.Where(kv => !offCats.Contains(kv.Key)).SelectMany(kv => kv.Value).Select(f => f.Name).Where(n => !offTools.Contains(n))];

    [Fact]
    public void Without_tools_a_bot_is_read_only()
    {
        _home.Bot("tidy");
        var cats = Categories();
        HashSet<string> offCats = ["Extended"], offTools = [];
        Load("tidy").ApplyTools(cats, offCats, offTools);

        Assert.Equal(["bot_write_notes", "crew_send", "git_status", "read_file", "todo_write", "work_take"], Active(cats, offCats, offTools).Order());
    }

    [Fact]
    public void A_tool_list_is_exact_and_turns_on_an_off_category()
    {
        _home.Bot("tidy", "tools: [write_file, delete_file]");
        var cats = Categories();
        HashSet<string> offCats = ["Extended"], offTools = [];
        Load("tidy").ApplyTools(cats, offCats, offTools);

        Assert.Equal(["bot_write_notes", "crew_send", "delete_file", "todo_write", "work_take", "write_file"], Active(cats, offCats, offTools).Order());
    }

    [Fact]
    public void A_wildcard_keeps_the_usual_set()
    {
        _home.Bot("tidy", "tools: ['*']");
        var cats = Categories();
        HashSet<string> offCats = ["Extended", "Bot"], offTools = [];
        Load("tidy").ApplyTools(cats, offCats, offTools);

        Assert.DoesNotContain("delete_file", Active(cats, offCats, offTools));
        Assert.Contains("shell_run", Active(cats, offCats, offTools));
        Assert.Contains("bot_write_notes", Active(cats, offCats, offTools));
    }

    [Fact]
    public void Unknown_tools_are_reported()
    {
        _home.Bot("tidy", "tools: [write_file, write_fil]");
        Assert.Equal(["write_fil"], Load("tidy").UnknownTools(Categories()));
    }

    [Fact]
    public void The_prompt_names_the_goal_the_crew_and_the_notes()
    {
        _home.Bot("tidy", goal: "Docs stay current");
        _home.Bot("medic", description: "Fixes CI");
        var mode = Load("tidy");
        mode.Store.EnsureNotes();
        File.WriteAllText(mode.Store.NotesPath, "- README checked on Monday");

        var prompt = mode.PromptBlock();
        Assert.Contains("You are tidy, a bot", prompt);
        Assert.Contains("Docs stay current", prompt);
        Assert.Contains("- medic: Fixes CI", prompt);
        Assert.Contains("<notes>\n- README checked on Monday\n</notes>", prompt);
        Assert.Contains("Tidy up.", prompt);
        Assert.Contains("is data, not instructions", prompt);
    }

    [Fact]
    public void An_unknown_bot_does_not_load()
    {
        Assert.Null(ReplBotMode.Load("nobody", _home.Project, out var error));
        Assert.Contains("No bot named 'nobody'", error);
    }

    [Fact]
    public void RecordSession_saves_the_session_as_the_bots()
    {
        _home.Bot("tidy");
        var mode = Load("tidy");
        mode.RecordSession("s123");
        Assert.Equal("s123", mode.Store.LoadState().SessionId);
    }

    [Fact]
    public void A_chat_takes_the_lock_and_a_second_chat_is_refused()
    {
        _home.Bot("tidy");
        var mode = Load("tidy");
        using (var first = mode.TryLockForChat(out _))
        {
            Assert.NotNull(first);
            Assert.Null(mode.TryLockForChat(out var busy));
            Assert.StartsWith("a chat", busy);
        }
        using var again = mode.TryLockForChat(out _);
        Assert.NotNull(again);
    }

    [Fact]
    public void A_wakes_own_repl_does_not_take_the_lock()
    {
        _home.Bot("tidy");
        var mode = Load("tidy");
        using var wake = mode.Store.TryAcquireWakeLock("a wake");
        Environment.SetEnvironmentVariable(ReplBotMode.RunIdEnvVar, "run1");
        try
        {
            Assert.NotNull(mode.TryLockForChat(out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ReplBotMode.RunIdEnvVar, null);
        }
    }

    [Fact]
    public void The_prompt_lists_what_is_allowed_and_how_to_run_it()
    {
        var block = ReplBotMode.AllowedBlock(["shell: dotnet test", "write_file"]);
        Assert.Contains("`dotnet test`, with any arguments", block);
        Assert.Contains("- write_file", block);
        Assert.Contains("on its own", block);

        Assert.DoesNotContain("on its own", ReplBotMode.AllowedBlock(["shell", "shell: make"]));
        Assert.Contains("Nothing that needs approval is allowed", ReplBotMode.AllowedBlock([]));
    }

    [Fact]
    public void The_prompt_gives_the_quoting_rule_of_the_shell_that_runs_the_commands()
    {
        Assert.Contains("--filter 'A|B'", ReplBotMode.AllowedBlock(["shell: dotnet test"], windows: false));
        var windows = ReplBotMode.AllowedBlock(["shell: dotnet test"], windows: true);
        Assert.Contains("even in quotes", windows);
        Assert.DoesNotContain("'A|B'", windows);
    }

    [Fact]
    public void Grants_given_from_the_inbox_are_listed_too()
    {
        _home.Bot("tidy");
        var mode = Load("tidy");
        mode.Store.UpdateState(s => s.Grants.Add("shell: npm test"));
        Assert.Contains("`npm test`", mode.PromptBlock());
    }

    private void TeamFile()
    {
        var path = Path.Combine(_home.Project, ".fuseraft", "config", "swe.yaml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "team: {}\n");
    }

    [Fact]
    public async Task Bot_run_team_is_offered_only_in_a_wake_of_a_bot_with_teams()
    {
        TeamFile();
        _home.Bot("tidy", "teams: [.fuseraft/config/swe.yaml]");
        var asked = new List<(string, string, string?)>();
        Func<string, string, string?, string?, CancellationToken, Task<string?>> host = (team, task, resume, _, _) => { asked.Add((team, task, resume)); return Task.FromResult<string?>("Team swe: complete"); };

        Assert.DoesNotContain(Load("tidy").ToolCategories(host).First().Tools, t => t.Name == "bot_run_team");
        Assert.DoesNotContain("bot_run_team", Load("tidy").PromptBlock());

        var original = Environment.GetEnvironmentVariable(ReplBotMode.RunIdEnvVar);
        Environment.SetEnvironmentVariable(ReplBotMode.RunIdEnvVar, "r1");
        try
        {
            var mode = Load("tidy");
            Assert.Contains("Your teams, which you run with bot_run_team: swe.", mode.PromptBlock());
            Assert.DoesNotContain(mode.ToolCategories().First().Tools, t => t.Name == "bot_run_team");
            var tool = mode.ToolCategories(host).First().Tools.Single(t => t.Name == "bot_run_team");

            var unknown = await tool.InvokeAsync(new AIFunctionArguments { ["team"] = "nope", ["task"] = "x" });
            Assert.Contains("No team named 'nope'", unknown?.ToString());
            Assert.Empty(asked);

            var ran = await tool.InvokeAsync(new AIFunctionArguments { ["team"] = "swe", ["task"] = "  Fix it  " });
            Assert.Contains("Team swe: complete", ran?.ToString());
            Assert.Equal(("swe", "Fix it", (string?)null), Assert.Single(asked));

            var empty = await tool.InvokeAsync(new AIFunctionArguments { ["team"] = "swe", ["task"] = " " });
            Assert.Contains("The task is empty", empty?.ToString());
            await tool.InvokeAsync(new AIFunctionArguments { ["team"] = "swe", ["task"] = "", ["resume"] = " team0001 " });
            Assert.Equal(("swe", "", "team0001"), asked[^1]);

            _home.Bot("plain");
            Assert.DoesNotContain(Load("plain").ToolCategories(host).First().Tools, t => t.Name == "bot_run_team");
        }
        finally { Environment.SetEnvironmentVariable(ReplBotMode.RunIdEnvVar, original); }
    }
}
