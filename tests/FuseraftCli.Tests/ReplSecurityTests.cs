using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure;

namespace FuseraftCli.Tests;

/// <summary>The REPL's file and shell protections: a project's files can add to them, and only an approval takes one away.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplSecurityTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-repl-security").FullName;
    private readonly string _project;

    public ReplSecurityTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        _project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        Directory.Delete(_root, recursive: true);
    }

    private ProjectSession Project(string json)
    {
        Directory.CreateDirectory(Path.Combine(_project, ".fuseraft"));
        File.WriteAllText(Path.Combine(_project, ProjectSettings.FileName), json);
        return ProjectSettings.Session(_project);
    }

    [Fact]
    public void A_team_files_denyCredentialFiles_false_no_longer_opens_credential_files_to_chats()
    {
        var warnings = new List<string>();
        var team = new SecurityConfig { DenyCredentialFiles = false };

        var security = ReplSecurity.For(team, ProjectSession.None, warnings);

        Assert.True(security.DenyCredentialFiles);
        Assert.Contains("**/id_rsa", security.FileSystemDeny);
        Assert.Contains(warnings, w => w.Contains("can't turn protection off"));
    }

    [Fact]
    public void Credential_files_open_only_once_the_project_file_asking_for_it_is_approved()
    {
        var pending = Project("""{"security":{"denyCredentialFiles":false}}""");
        var before = ReplSecurity.For(null, pending, []);
        Assert.True(before.DenyCredentialFiles);
        Assert.Contains("**/id_rsa", before.FileSystemDeny);

        ProjectApprovals.Approve(_project, pending.Pending!);
        var after = ReplSecurity.For(null, ProjectSettings.Session(_project), []);

        Assert.False(after.DenyCredentialFiles);
        Assert.DoesNotContain("**/id_rsa", after.FileSystemDeny);
        Assert.Contains("**/.env", after.FileSystemDeny);
    }

    [Fact]
    public void Deny_rules_from_the_team_file_and_the_project_add_to_the_built_in_ones_without_approval()
    {
        var team = new SecurityConfig
        {
            ShellPolicy = new ShellPolicy { Deny = ["terraform apply"] },
            FileSystemPermissions = new FileSystemPermissions { Deny = ["infra/prod/**"] },
        };
        var project = Project("""{"security":{"fileSystemDeny":["secrets/**"],"shellDeny":["kubectl delete"]}}""");

        var security = ReplSecurity.For(team, project, []);

        Assert.True(project.Approved);
        Assert.Contains("secrets/**", security.FileSystemDeny);
        Assert.Contains("infra/prod/**", security.FileSystemDeny);
        Assert.Contains("**/.env", security.FileSystemDeny);
        Assert.Contains("terraform apply", security.ShellPolicy.Deny);
        Assert.Contains("kubectl delete", security.ShellPolicy.Deny);
        Assert.Contains(".env", security.ShellPolicy.Deny);
    }
}
