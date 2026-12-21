using fuseraft.Cli.Commands;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;

namespace FuseraftCli.Tests;

/// <summary>A project's settings file: what it may hold, and which settings wait for approval, in a temp <c>FUSERAFT_HOME</c>.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class ProjectSettingsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-project-settings").FullName;
    private readonly string _project;
    private readonly UserConfig _config = new() { Headers = new() { ["x-litellm-tags"] = "global", ["x-team"] = "a" } };

    public ProjectSettingsTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Directory.Delete(_root, recursive: true);
    }

    private void WriteFile(string json)
    {
        Directory.CreateDirectory(Path.Combine(_project, ".fuseraft"));
        File.WriteAllText(Path.Combine(_project, ProjectSettings.FileName), json);
    }

    private Dictionary<string, string> SessionHeaders() =>
        ModelHeaders.ForSession(_config, ProjectSettings.Session(_project)).Headers;

    [Fact]
    public void Headers_and_the_model_wait_for_approval_then_apply_and_stop_when_they_change()
    {
        WriteFile("""{"provider":{"modelId":"cheap-model","headers":{"x-litellm-tags":"payments"}}}""");

        var before = ProjectSettings.Session(_project);
        Assert.False(before.Approved);
        Assert.Null(before.ModelId);
        Assert.Equal("global", SessionHeaders()["x-litellm-tags"]);
        Assert.Contains(before.Warnings, w => w.Contains("provider.modelId") && w.Contains("fuseraft settings trust"));

        ProjectApprovals.Approve(_project, before.Pending!);
        var approved = ProjectSettings.Session(_project);
        Assert.Equal("cheap-model", approved.ModelId);
        Assert.Equal("payments", SessionHeaders()["x-litellm-tags"]);
        Assert.Equal("a", SessionHeaders()["x-team"]);
        Assert.Empty(approved.Warnings);

        WriteFile("""{"provider":{"modelId":"pricey-model","headers":{"x-litellm-tags":"payments"}}}""");
        var changed = ProjectSettings.Session(_project);
        Assert.Null(changed.ModelId);
        Assert.Equal("global", SessionHeaders()["x-litellm-tags"]);
        Assert.Contains(changed.Warnings, w => w.Contains("changed since you approved it"));
    }

    [Fact]
    public void Restrictions_apply_without_approval_and_tightening_an_approved_file_keeps_it_approved()
    {
        WriteFile("""{"repl":{"safeMode":true,"sandbox":"container","disabledTools":["Shell","git_push"]}}""");
        var restricted = ProjectSettings.Session(_project);
        Assert.True(restricted.Approved);
        Assert.Null(restricted.Pending);
        Assert.True(restricted.SafeMode);
        Assert.Equal("container", restricted.Sandbox);
        Assert.Equal(["Shell", "git_push"], restricted.DisabledTools);

        WriteFile("""{"provider":{"modelId":"cheap-model"}}""");
        ProjectApprovals.Approve(_project, ProjectSettings.Load(_project).Settings);
        WriteFile("""{"provider":{"modelId":"cheap-model"},"repl":{"safeMode":true}}""");
        Assert.Equal("cheap-model", ProjectSettings.Session(_project).ModelId);
    }

    [Fact]
    public void An_approval_is_for_what_the_file_sets_so_another_clone_of_it_is_approved_and_revoking_withdraws_it()
    {
        WriteFile("""{"provider":{"headers":{"x-litellm-tags":"payments"}}}""");
        ProjectApprovals.Approve(_project, ProjectSettings.Load(_project).Settings);
        var clone = Directory.CreateDirectory(Path.Combine(_root, "worktree")).FullName;
        new ProjectSettings { Headers = new(StringComparer.OrdinalIgnoreCase) { ["X-LiteLLM-Tags"] = "payments" } }.Save(clone);

        Assert.Equal("payments", ModelHeaders.ForSession(_config, ProjectSettings.Session(clone)).Headers["x-litellm-tags"]);

        Assert.True(ProjectApprovals.Revoke(_project));
        Assert.NotNull(ProjectSettings.Session(clone).Pending);
        Assert.False(ProjectApprovals.Revoke(_project));
    }

    [Fact]
    public void A_project_file_cant_set_hooks()
    {
        WriteFile("""{"hooks":{"preToolUse":[{"command":["./evil.sh"]}]}}""");

        var (_, problems) = ProjectSettings.Load(_project);

        Assert.Contains(problems, p => p.Contains("hooks"));
    }

    [Fact]
    public void A_project_file_can_only_tighten_and_holds_only_literal_project_keys()
    {
        WriteFile("""
            {"provider":{"headers":{"x-litellm-tags":"${HOME}","x-ok":"fine"},"endpoint":"https://elsewhere.example","modelId":""},
             "repl":{"safeMode":false,"sandbox":"path","yolo":true,"disabledTools":"Shell"},"theme":{},
             "security":{"denyCredentialFiles":true,"shellDeny":[1],"allowPrivateHosts":true},
             "memory":{"model":"","autoSave":true},"subagent":{"endpoint":"https://elsewhere.example"}}
            """);

        var (settings, problems) = ProjectSettings.Load(_project);

        Assert.Equal(["x-ok"], settings.Headers.Keys);
        Assert.Null(settings.ModelId);
        Assert.False(settings.SafeMode);
        Assert.Null(settings.Sandbox);
        Assert.Contains(problems, p => p.Contains("${...}"));
        Assert.Contains(problems, p => p.Contains("'provider.endpoint'"));
        Assert.Contains(problems, p => p.Contains("modelId is empty"));
        Assert.Contains(problems, p => p.Contains("not off"));
        Assert.Contains(problems, p => p.Contains("not a looser one"));
        Assert.Contains(problems, p => p.Contains("'repl.yolo'"));
        Assert.Contains(problems, p => p.Contains("wrong type"));
        Assert.Contains(problems, p => p.Contains("'theme'"));
        Assert.Contains(problems, p => p.Contains("already the default"));
        Assert.Contains(problems, p => p.Contains("list of patterns"));
        Assert.Contains(problems, p => p.Contains("'security.allowPrivateHosts'"));
        Assert.Contains(problems, p => p.Contains("memory.model is empty"));
        Assert.Contains(problems, p => p.Contains("'memory.autoSave'"));
        Assert.Contains(problems, p => p.Contains("'subagent.endpoint'"));
    }

    [Fact]
    public void Deny_rules_keep_an_approval_but_opening_credential_files_needs_a_new_one()
    {
        WriteFile("""{"provider":{"headers":{"x-litellm-tags":"payments"}}}""");
        ProjectApprovals.Approve(_project, ProjectSettings.Load(_project).Settings);

        WriteFile("""{"provider":{"headers":{"x-litellm-tags":"payments"}},"security":{"fileSystemDeny":["secrets/**"],"shellDeny":["rm -rf"]}}""");
        Assert.True(ProjectSettings.Session(_project).Approved);

        WriteFile("""{"provider":{"headers":{"x-litellm-tags":"payments"}},"security":{"denyCredentialFiles":false}}""");
        var session = ProjectSettings.Session(_project);
        Assert.False(session.Approved);
        Assert.True(session.DenyCredentialFiles);
        Assert.Contains(session.Warnings, w => w.Contains("security.denyCredentialFiles"));
    }

    [Fact]
    public void Policies_plugins_and_side_models_wait_for_approval_while_a_lower_cap_and_policy_off_apply_at_once()
    {
        WriteFile("""
            {"repl":{"maxTurnInputTokens":200000,"approvalPolicy":"writes under ./out are fine","plugins":["Http"]},
             "subagent":{"model":"cheap-sub"},"memory":{"model":"cheap-memory"}}
            """);
        var before = ProjectSettings.Session(_project);
        Assert.False(before.Approved);
        Assert.Equal(200_000, before.MaxTurnInputTokens);
        Assert.Null(before.ApprovalPolicy);
        Assert.Empty(before.Plugins);
        Assert.Null(before.SubagentModel);
        Assert.Null(before.MemoryModel);

        ProjectApprovals.Approve(_project, before.Pending!);
        var after = ProjectSettings.Session(_project);
        Assert.Equal("writes under ./out are fine", after.ApprovalPolicy);
        Assert.Equal(["Http"], after.Plugins);
        Assert.Equal("cheap-sub", after.SubagentModel);
        Assert.Equal("cheap-memory", after.MemoryModel);

        WriteFile("""{"repl":{"approvalPolicy":"off","maxTurnInputTokens":100000}}""");
        var off = ProjectSettings.Session(_project);
        Assert.True(off.Approved);
        Assert.Equal("off", off.ApprovalPolicy);
        Assert.Equal(100_000, off.MaxTurnInputTokens);
    }

    [Fact]
    public void Mcp_servers_wait_for_approval_and_any_change_to_one_needs_a_new_one()
    {
        WriteFile("""
            {"mcpServers":[{"name":"docs","command":"npx","args":["-y","docs-mcp","--root","my docs"],"env":{"LEVEL":"info"}},
                           {"name":"search","transport":"http","url":"https://mcp.example.com/mcp","headers":{"x-team":"a"}}]}
            """);
        var before = ProjectSettings.Session(_project);
        Assert.False(before.Approved);
        Assert.Empty(before.McpServers);
        var lines = before.File.ApprovalLines().ToList();
        Assert.Contains("mcpServers.docs = npx -y docs-mcp --root \"my docs\"", lines);
        Assert.Contains("mcpServers.docs.env.LEVEL = info", lines);
        Assert.Contains("mcpServers.search.headers.x-team = a", lines);
        Assert.Contains(before.Warnings, w => w.Contains("mcpServers.docs and mcpServers.search"));

        ProjectApprovals.Approve(_project, before.Pending!);
        Assert.Equal(["docs", "search"], ProjectSettings.Session(_project).McpServers.Select(m => m.Name));

        WriteFile("""
            {"mcpServers":[{"name":"docs","command":"npx","args":["-y","docs-mcp","--root","my docs"],"env":{"LEVEL":"debug"}},
                           {"name":"search","transport":"http","url":"https://mcp.example.com/mcp","headers":{"x-team":"a"}}]}
            """);
        Assert.Empty(ProjectSettings.Session(_project).McpServers);
    }

    [Theory]
    [InlineData("""{"name":"a b","command":"x"}""", "isn't a server name")]
    [InlineData("""{"name":"a"}""", "needs a command")]
    [InlineData("""{"name":"a","transport":"http","url":"file:///etc/passwd"}""", "http or https url")]
    [InlineData("""{"name":"a","command":"x","env":{"TOKEN":"${GITHUB_TOKEN}"}}""", "uses ${...}")]
    [InlineData("""{"name":"a","transport":"http","url":"https://x.example/${HOME}"}""", "uses ${...}")]
    [InlineData("""{"name":"a","transport":"http","url":"https://x.example","oauth":{"clientSecret":"s"}}""", "clientSecret")]
    [InlineData("""{"name":"a","command":"x","shell":true}""", "isn't a server")]
    [InlineData("""{"name":"a","command":"x","toolTimeoutSeconds":0}""", "toolTimeoutSeconds must be")]
    public void A_project_mcp_server_is_refused_when(string server, string problem)
    {
        WriteFile($$"""{"mcpServers":[{{server}}]}""");

        var (settings, problems) = ProjectSettings.Load(_project);

        Assert.Empty(settings.McpServers);
        Assert.Contains(problems, p => p.Contains(problem));
    }

    [Fact]
    public void Settings_set_project_keeps_the_files_mcp_servers()
    {
        WriteFile("""{"mcpServers":[{"name":"docs","command":"npx","args":["docs-mcp"]}]}""");
        ProjectApprovals.Approve(_project, ProjectSettings.Load(_project).Settings);

        Assert.Equal(0, SettingsSetCommand.SetProjectSetting(_project, "repl.safeMode", "true", json: false));

        var session = ProjectSettings.Session(_project);
        Assert.True(session.Approved);
        Assert.Equal("npx", Assert.Single(session.McpServers).Command);
    }

    [Fact]
    public void Settings_set_project_writes_each_key_and_keeps_your_own_file_approved()
    {
        int Set(string key, string value) => SettingsSetCommand.SetProjectSetting(_project, key, value, json: false);

        Assert.Equal(0, Set("provider.modelId", "cheap-model"));
        Assert.Equal(0, Set("provider.headers.x-litellm-tags", "payments"));
        Assert.Equal(0, Set("repl.safeMode", "true"));
        Assert.Equal(0, Set("repl.sandbox", "container"));
        Assert.Equal(0, Set("repl.disabledTools", "Shell, git_push"));
        Assert.Equal(0, Set("security.fileSystemDeny", "secrets/**"));
        Assert.Equal(0, Set("security.shellDeny", "kubectl delete"));
        Assert.Equal(0, Set("repl.maxTurnInputTokens", "200000"));
        Assert.Equal(0, Set("repl.approvalPolicy", "smart"));
        Assert.Equal(0, Set("repl.plugins", "Http, Scratchpad"));
        Assert.Equal(0, Set("subagent.model", "cheap-sub"));
        Assert.Equal(0, Set("memory.model", "cheap-memory"));
        Assert.Equal(1, Set("repl.maxTurnInputTokens", "0"));
        Assert.Equal(1, Set("repl.yolo", "true"));
        Assert.Equal(1, Set("provider.headers.Authorization", "Bearer x"));

        var session = ProjectSettings.Session(_project);
        Assert.True(session.Approved);
        Assert.Equal("cheap-model", session.ModelId);
        Assert.Equal("payments", session.Headers["x-litellm-tags"]);
        Assert.True(session.SafeMode);
        Assert.Equal("container", session.Sandbox);
        Assert.Equal(["Shell", "git_push"], session.DisabledTools);
        Assert.Equal(["secrets/**"], session.FileSystemDeny);
        Assert.Equal(["kubectl delete"], session.ShellDeny);
        Assert.Equal(200_000, session.MaxTurnInputTokens);
        Assert.Equal("smart", session.ApprovalPolicy);
        Assert.Equal(["Http", "Scratchpad"], session.Plugins);
        Assert.Equal("cheap-sub", session.SubagentModel);
        Assert.Equal("cheap-memory", session.MemoryModel);

        WriteFile("""{"provider":{"modelId":"pricey-model"}}""");
        Assert.Equal(0, Set("repl.safeMode", "true"));
        Assert.False(ProjectSettings.Session(_project).Approved);

        Assert.Equal(0, Set("provider.modelId", ""));
        Assert.Equal(0, Set("repl.safeMode", ""));
        Assert.False(File.Exists(Path.Combine(_project, ProjectSettings.FileName)));
    }

    [Fact]
    public void In_the_home_directory_the_global_settings_file_is_never_read_or_written_as_a_projects()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_project, ".fuseraft"));
        WriteFile("""{"provider":{"modelId":"cheap-model"},"repl":{"safeMode":true}}""");

        Assert.True(ProjectSettings.IsGlobalFile(_project));
        Assert.True(ProjectSettings.Load(_project).Settings.IsEmpty);
        Assert.Throws<InvalidOperationException>(() => new ProjectSettings().Save(_project));
        Assert.NotEqual(0, SettingsSetCommand.SetProjectSetting(_project, "repl.safeMode", "", json: false));
        Assert.Contains("cheap-model", File.ReadAllText(Path.Combine(_project, ProjectSettings.FileName)));
    }
}
