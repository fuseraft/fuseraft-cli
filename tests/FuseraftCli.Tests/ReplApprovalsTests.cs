using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Interfaces;
using fuseraft.Infrastructure.Plugins;

namespace FuseraftCli.Tests;

public sealed class ReplApprovalsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("fuseraft-approvals-").FullName;
    private readonly string _workspace;
    private readonly ReplApprovalStore _store;

    public ReplApprovalsTests()
    {
        _workspace = Directory.CreateDirectory(Path.Combine(_dir, "project")).FullName;
        _store = new ReplApprovalStore(Path.Combine(_dir, "approvals.json"), _workspace);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ReplApprovals New() => new(_store, _workspace);

    // Answers every prompt with `answer`, recording the "always" label each one offered.
    private static Func<ApprovalOffer, Task<ApprovalAnswer>> Answer(ApprovalAnswer answer, List<string?> offered) =>
        offer =>
        {
            offered.Add(offer.Always);
            return Task.FromResult(answer);
        };

    [Fact]
    public async Task Always_for_a_command_covers_its_programs_and_is_saved_for_the_directory()
    {
        var offered = new List<string?>();

        Assert.True(await New().ShellAsync("npm install && npm test", Answer(ApprovalAnswer.Always, offered)));

        Assert.Equal("commands using npm (saved for this directory)", Assert.Single(offered));
        var later = New(); // a later session in the same directory
        Assert.True(await later.ShellAsync("npm run build", Answer(ApprovalAnswer.No, offered)));
        Assert.Single(offered); // not asked again
        Assert.False(await later.ShellAsync("npm test | tee log", Answer(ApprovalAnswer.No, offered))); // tee isn't covered
    }

    [Fact]
    public async Task An_interpreter_is_remembered_for_the_session_only()
    {
        var offered = new List<string?>();
        var approvals = New();

        await approvals.ShellAsync("python3 build.py", Answer(ApprovalAnswer.Always, offered));

        Assert.Equal("commands using python3", offered[0]);
        Assert.True(await approvals.ShellAsync("python3 other.py", Answer(ApprovalAnswer.No, offered)));
        Assert.Empty(_store.Load().Programs);
    }

    [Theory]
    [InlineData("LD_PRELOAD=./x.so ls")]
    [InlineData("./build.sh")]
    [InlineData("echo \"$(rm -rf x)\"")]
    [InlineData("cd src")]
    public void Always_is_not_offered_for_commands_it_cannot_name_safely(string command) =>
        Assert.Null(ReplApprovals.Programs(command));

    [Fact]
    public async Task Yes_is_not_remembered()
    {
        var offered = new List<string?>();
        var approvals = New();

        await approvals.ShellAsync("make", Answer(ApprovalAnswer.Yes, offered));
        await approvals.ShellAsync("make", Answer(ApprovalAnswer.Yes, offered));

        Assert.Equal(2, offered.Count);
    }

    [Fact]
    public async Task Always_for_a_file_write_covers_the_workspace_for_this_session_only()
    {
        var offered = new List<string?>();
        var approvals = New();

        await approvals.FileWriteAsync(Path.Combine(_workspace, "a.cs"), Answer(ApprovalAnswer.Always, offered));
        Assert.True(await approvals.FileWriteAsync(Path.Combine(_workspace, "src", "b.cs"), Answer(ApprovalAnswer.No, offered)));
        Assert.Single(offered);

        Assert.False(await New().FileWriteAsync(Path.Combine(_workspace, "a.cs"), Answer(ApprovalAnswer.No, offered)));
        Assert.Null(await LabelFor(approvals, Path.Combine(_dir, "outside.cs")));
    }

    private static async Task<string?> LabelFor(ReplApprovals approvals, string path)
    {
        string? label = "unset";
        await approvals.FileWriteAsync(path, o => { label = o.Always; return Task.FromResult(ApprovalAnswer.No); });
        return label;
    }

    [Fact]
    public async Task Always_for_a_git_or_http_tool_is_saved_by_tool_name()
    {
        var offered = new List<string?>();

        await New().ToolActionAsync("Git", "git_commit", "fix: x", Answer(ApprovalAnswer.Always, offered));

        Assert.Equal("all git_commit calls (saved for this directory)", offered[0]);
        Assert.Equal(["git_commit"], _store.Load().Tools);
        Assert.True(await New().ToolActionAsync("Git", "git_commit", "another", Answer(ApprovalAnswer.No, offered)));
        Assert.False(await New().ToolActionAsync("Git", "git_push", "origin", Answer(ApprovalAnswer.No, offered)));
    }

    [Fact]
    public async Task A_filesystem_action_is_offered_only_inside_the_workspace_and_not_saved()
    {
        var offered = new List<string?>();
        var approvals = New();
        var inside = Path.Combine(_workspace, "old.txt");

        await approvals.ToolActionAsync("FileSystem", "delete_file", inside, Answer(ApprovalAnswer.Always, offered));
        await approvals.ToolActionAsync("FileSystem", "move_file", $"{inside} → {Path.Combine(_dir, "out.txt")}", Answer(ApprovalAnswer.No, offered));

        Assert.Equal(["all delete_file calls in the workspace, this session", null], offered);
        Assert.True(await approvals.ToolActionAsync("FileSystem", "delete_file", Path.Combine(_workspace, "b.txt"), Answer(ApprovalAnswer.No, offered)));
        Assert.Empty(_store.Load().Tools);
    }

    [Fact]
    public async Task A_sandbox_escape_is_never_offered_always_nor_answered_by_one()
    {
        var offered = new List<string?>();
        var approvals = New();
        await approvals.ToolActionAsync("FileSystem", "read_file", Path.Combine(_workspace, "a"), Answer(ApprovalAnswer.Always, offered));

        var escaped = await approvals.ToolActionAsync("FileSystem", "read_file",
            $"/etc/hosts {IncludedRootsState.EscapeMarker} — grants '/etc' for the rest of this session", Answer(ApprovalAnswer.No, offered));

        Assert.False(escaped);
        Assert.Null(offered[^1]);
    }

    [Fact]
    public async Task Clear_forgets_saved_and_session_answers()
    {
        var offered = new List<string?>();
        var approvals = New();
        await approvals.ShellAsync("npm test", Answer(ApprovalAnswer.Always, offered));
        await approvals.FileWriteAsync(Path.Combine(_workspace, "a"), Answer(ApprovalAnswer.Always, offered));

        approvals.Clear();

        Assert.Empty(_store.Load().Programs);
        Assert.False(await approvals.ShellAsync("npm test", Answer(ApprovalAnswer.No, offered)));
        Assert.False(await approvals.FileWriteAsync(Path.Combine(_workspace, "a"), Answer(ApprovalAnswer.No, offered)));
    }

    [Fact]
    public async Task Saved_answers_belong_to_their_directory()
    {
        var offered = new List<string?>();
        await New().ShellAsync("npm test", Answer(ApprovalAnswer.Always, offered));

        var other = Directory.CreateDirectory(Path.Combine(_dir, "other")).FullName;
        var elsewhere = new ReplApprovals(new ReplApprovalStore(Path.Combine(_dir, "approvals.json"), other), other);

        Assert.False(await elsewhere.ShellAsync("npm test", Answer(ApprovalAnswer.No, offered)));
    }

    // Answers every prompt with `answer`, recording every offer it was shown.
    private static Func<ApprovalOffer, Task<ApprovalAnswer>> Record(ApprovalAnswer answer, List<ApprovalOffer> offers) =>
        offer =>
        {
            offers.Add(offer);
            return Task.FromResult(answer);
        };

    private static Func<ApprovalOffer, Task<ApprovalAnswer>> Unasked =>
        _ => throw new InvalidOperationException("asked");

    [Fact]
    public async Task Never_for_a_command_blocks_its_program_anywhere_and_is_saved()
    {
        var offers = new List<ApprovalOffer>();

        Assert.False(await New().ShellAsync("git push origin main", Record(ApprovalAnswer.Never, offers)));

        Assert.Equal("commands using git (saved for this directory)", offers[0].Never);
        Assert.Equal(["git"], _store.Load().DeniedPrograms);
        var later = New();
        Assert.False(await later.ShellAsync("make && git push", Unasked));
        Assert.False(await later.ShellAsync("/usr/bin/git status", Unasked));
        Assert.True(later.ShellDenied("git log"));
        Assert.False(later.ShellDenied("make test"));
    }

    [Theory]
    [InlineData("bash -c \"git push\"")]
    [InlineData("sh -c 'cd x; git push'")]
    [InlineData("eval git push")]
    [InlineData("echo \"$(git push)\"")]
    [InlineData("python3 -c \"import os; os.system('git push')\"")]
    public async Task Never_holds_where_the_program_is_hidden_inside_code(string command)
    {
        await New().ShellAsync("git push", Record(ApprovalAnswer.Never, []));

        Assert.True(New().ShellDenied(command));
    }

    [Fact]
    public async Task Never_doesnt_block_a_plain_command_that_only_mentions_the_program()
    {
        await New().ShellAsync("git push", Record(ApprovalAnswer.Never, []));

        Assert.False(New().ShellDenied("grep git README.md"));
    }

    [Fact]
    public async Task Never_wins_over_always()
    {
        _store.Add(programs: ["git"], tool: "http_post", deniedPrograms: ["git"], deniedTool: "http_post");
        var approvals = New();

        Assert.False(await approvals.ShellAsync("git status", Unasked));
        Assert.False(await approvals.ToolActionAsync("Http", "http_post", "u", Unasked));
    }

    [Fact]
    public async Task Never_isnt_offered_for_a_command_with_several_programs()
    {
        var offers = new List<ApprovalOffer>();

        await New().ShellAsync("make && git push", Record(ApprovalAnswer.Never, offers));

        Assert.Null(offers[0].Never);
        Assert.Empty(_store.Load().DeniedPrograms);
    }

    [Fact]
    public async Task Never_for_a_tool_is_saved_by_tool_name()
    {
        var offers = new List<ApprovalOffer>();

        Assert.False(await New().ToolActionAsync("Git", "git_push", "origin", Record(ApprovalAnswer.Never, offers)));

        Assert.Equal("all git_push calls (saved for this directory)", offers[0].Never);
        Assert.Equal(["git_push"], _store.Load().DeniedTools);
        Assert.False(await New().ToolActionAsync("Git", "git_push", "upstream", Unasked));
        Assert.True(New().ToolDenied("Git", "git_push", "x"));
        Assert.False(New().ToolDenied("Git", "git_commit", "x"));
    }

    [Fact]
    public async Task Never_for_a_filesystem_action_lasts_the_session_inside_the_workspace()
    {
        var approvals = New();
        await approvals.ToolActionAsync("FileSystem", "delete_file", Path.Combine(_workspace, "a"), Record(ApprovalAnswer.Never, []));

        Assert.True(approvals.ToolDenied("FileSystem", "delete_file", Path.Combine(_workspace, "b")));
        Assert.False(approvals.ToolDenied("FileSystem", "delete_file", Path.Combine(_dir, "outside")));
        Assert.Empty(_store.Load().DeniedTools);
        Assert.False(New().ToolDenied("FileSystem", "delete_file", Path.Combine(_workspace, "b")));
    }

    [Fact]
    public async Task A_sandbox_escape_is_never_offered_never_nor_blocked_by_one()
    {
        var offers = new List<ApprovalOffer>();
        var approvals = New();
        await approvals.ToolActionAsync("FileSystem", "read_file", Path.Combine(_workspace, "a"), Record(ApprovalAnswer.Never, offers));

        var escape = $"/etc/hosts {IncludedRootsState.EscapeMarker} — grants '/etc' for the rest of this session";
        Assert.True(await approvals.ToolActionAsync("FileSystem", "read_file", escape, Record(ApprovalAnswer.Yes, offers)));

        Assert.Equal(ApprovalOffer.None, offers[^1]);
        Assert.False(approvals.ToolDenied("FileSystem", "read_file", escape));
    }

    [Fact]
    public async Task Clear_forgets_never_answers()
    {
        var approvals = New();
        await approvals.ShellAsync("git push", Record(ApprovalAnswer.Never, []));
        await approvals.ToolActionAsync("Http", "http_post", "https://x", Record(ApprovalAnswer.Never, []));

        approvals.Clear();

        Assert.False(approvals.ShellDenied("git push"));
        Assert.False(approvals.ToolDenied("Http", "http_post", "https://x"));
        Assert.Empty(_store.Load().DeniedPrograms);
        Assert.Empty(_store.Load().DeniedTools);
    }

    [Fact]
    public async Task Describe_lists_never_answers()
    {
        var approvals = New();
        await approvals.ShellAsync("git push", Record(ApprovalAnswer.Never, []));
        await approvals.ToolActionAsync("FileSystem", "delete_file", Path.Combine(_workspace, "a"), Record(ApprovalAnswer.Never, []));

        var summary = approvals.Describe();

        Assert.Equal(["git"], summary.DeniedPrograms);
        Assert.Contains("never: delete_file calls in the workspace", summary.Session);
        Assert.False(summary.IsEmpty);
    }

    [Fact]
    public async Task A_policy_that_allows_a_call_skips_the_prompt()
    {
        var policy = new ReplApprovalPolicy { Setting = "reads are fine", CreateClient = () => new ScriptedChatClient("""{"requiresApproval": false, "reason": "read-only"}""") };
        var approvals = new ReplApprovals(_store, _workspace, policy);

        Assert.True(await approvals.ShellAsync("ls -la", Unasked));
        Assert.True(await approvals.ToolActionAsync("Git", "git_commit", "x", Unasked));
    }

    [Fact]
    public async Task A_policy_that_asks_passes_its_reason_to_the_prompt()
    {
        var policy = new ReplApprovalPolicy { Setting = "smart", CreateClient = () => new ScriptedChatClient("""{"requiresApproval": true, "reason": "pushes to a remote"}""") };
        var offers = new List<ApprovalOffer>();

        Assert.False(await new ReplApprovals(_store, _workspace, policy).ShellAsync("git push", Record(ApprovalAnswer.No, offers)));

        Assert.Equal("pushes to a remote", offers[0].Reason);
        Assert.NotNull(offers[0].Always);
    }

    [Fact]
    public async Task A_policy_never_overrides_never()
    {
        var policy = new ReplApprovalPolicy { Setting = "everything is fine", CreateClient = () => new ScriptedChatClient("""{"requiresApproval": false, "reason": "ok"}""") };
        await New().ShellAsync("git push", Record(ApprovalAnswer.Never, []));
        await New().ToolActionAsync("Http", "http_post", "u", Record(ApprovalAnswer.Never, []));
        var approvals = new ReplApprovals(_store, _workspace, policy);

        Assert.False(await approvals.ShellAsync("git push", Unasked));
        Assert.False(await approvals.ToolActionAsync("Http", "http_post", "u", Unasked));
    }

    [Fact]
    public async Task A_policy_never_answers_a_sandbox_escape()
    {
        var policy = new ReplApprovalPolicy { Setting = "everything is fine", CreateClient = () => new ScriptedChatClient("""{"requiresApproval": false, "reason": "ok"}""") };
        var offers = new List<ApprovalOffer>();

        var escape = $"/etc/hosts {IncludedRootsState.EscapeMarker} — grants '/etc' for the rest of this session";
        Assert.False(await new ReplApprovals(_store, _workspace, policy).ToolActionAsync("FileSystem", "read_file", escape, Record(ApprovalAnswer.No, offers)));

        Assert.Single(offers);
    }
}
