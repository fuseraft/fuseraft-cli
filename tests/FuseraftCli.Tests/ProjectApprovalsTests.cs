using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;

namespace FuseraftCli.Tests;

/// <summary>A project's settings file, used only once approved as it is, in a temp <c>FUSERAFT_HOME</c>.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class ProjectApprovalsTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-approvals").FullName;
    private readonly string _project;
    private readonly UserConfig _config = new() { Headers = new() { ["x-litellm-tags"] = "global", ["x-team"] = "a" } };

    public ProjectApprovalsTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Directory.Delete(_root, recursive: true);
    }

    private void Write(params (string Name, string Value)[] headers) =>
        ModelHeaders.SaveProject(_project, headers.ToDictionary(h => h.Name, h => h.Value));

    [Fact]
    public void A_projects_headers_wait_for_approval_then_replace_the_global_ones_and_stop_when_the_file_changes()
    {
        Write(("x-litellm-tags", "payments"));

        var before = ModelHeaders.ForSession(_config, _project);
        Assert.Equal("global", before.Headers["x-litellm-tags"]);
        Assert.Equal("payments", before.Pending!["x-litellm-tags"]);
        Assert.Contains(before.Warnings, w => w.Contains("fuseraft settings trust"));

        ProjectApprovals.Approve(_project, before.Pending);
        var approved = ModelHeaders.ForSession(_config, _project);
        Assert.Equal("payments", approved.Headers["x-litellm-tags"]);
        Assert.Equal("a", approved.Headers["x-team"]);
        Assert.Null(approved.Pending);
        Assert.Empty(approved.Warnings);

        Write(("x-litellm-tags", "payments"), ("x-litellm-api-key", "sk-other"));
        var changed = ModelHeaders.ForSession(_config, _project);
        Assert.Equal("global", changed.Headers["x-litellm-tags"]);
        Assert.False(changed.Headers.ContainsKey("x-litellm-api-key"));
        Assert.Contains(changed.Warnings, w => w.Contains("changed since you approved it"));
    }

    [Fact]
    public void An_approval_is_for_what_the_file_sets_so_another_clone_of_it_is_approved_and_revoking_withdraws_it()
    {
        Write(("x-litellm-tags", "payments"));
        ProjectApprovals.Approve(_project, ModelHeaders.LoadProject(_project).Headers);
        var clone = Directory.CreateDirectory(Path.Combine(_root, "worktree")).FullName;
        ModelHeaders.SaveProject(clone, new Dictionary<string, string> { ["X-LiteLLM-Tags"] = "payments" });

        Assert.Equal("payments", ModelHeaders.ForSession(_config, clone).Headers["x-litellm-tags"]);

        Assert.True(ProjectApprovals.Revoke(_project));
        Assert.NotNull(ModelHeaders.ForSession(_config, clone).Pending);
        Assert.False(ProjectApprovals.Revoke(_project));
    }

    [Fact]
    public void A_project_file_holds_only_literal_headers()
    {
        Directory.CreateDirectory(Path.Combine(_project, ".fuseraft"));
        File.WriteAllText(Path.Combine(_project, ModelHeaders.ProjectFile),
            """{"provider":{"headers":{"x-litellm-tags":"${HOME}","x-ok":"fine"},"endpoint":"https://elsewhere.example"},"repl":{}}""");

        var (headers, problems) = ModelHeaders.LoadProject(_project);

        Assert.Equal(["x-ok"], headers.Keys);
        Assert.Contains(problems, p => p.Contains("${...}"));
        Assert.Contains(problems, p => p.Contains("provider.endpoint"));
        Assert.Contains(problems, p => p.Contains("'repl'"));
    }
}
