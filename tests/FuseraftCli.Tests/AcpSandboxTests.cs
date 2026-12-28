using System.Diagnostics;
using fuseraft.Core.Exceptions;
using fuseraft.Core.Models.Agents;
using fuseraft.Core.Models.Config;
using fuseraft.Infrastructure.Agents.Acp;
using fuseraft.Infrastructure.Plugins;
using Microsoft.Extensions.Logging.Abstractions;

namespace FuseraftCli.Tests;

public sealed class AcpSandboxTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-acpbox-").FullName;
    private string Workspace => Path.Combine(_root, "work");
    private string Home => Path.Combine(_root, "home");

    public AcpSandboxTests()
    {
        Directory.CreateDirectory(Path.Combine(Workspace, "src"));
        Directory.CreateDirectory(Path.Combine(Workspace, ".git"));
        Directory.CreateDirectory(Path.Combine(Home, ".claude"));
        File.WriteAllText(Path.Combine(Home, ".claude.json"), "{}");
        File.WriteAllText(Path.Combine(Workspace, ".env"), "TOKEN=fake-secret");
        File.WriteAllText(Path.Combine(Workspace, "src", ".env.local"), "TOKEN=fake-secret-2");
        File.WriteAllText(Path.Combine(Workspace, "src", "app.py"), "print('hi')");
        File.WriteAllText(Path.Combine(Workspace, ".git", ".env"), "not walked");
    }

    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static bool CanRun => OperatingSystem.IsLinux() && OsSandbox.Unavailable() is null;

    [Fact]
    public void DeniedFiles_FindsWorkspaceSecretsAtAnyDepth_AndNothingElse()
    {
        var denied = AcpSandbox.DeniedFiles(Workspace, new SecurityConfig(), NullLogger.Instance);

        Assert.Contains(Path.Combine(Workspace, ".env"), denied);
        Assert.Contains(Path.Combine(Workspace, "src", ".env.local"), denied);
        Assert.DoesNotContain(Path.Combine(Workspace, "src", "app.py"), denied);
        Assert.DoesNotContain(Path.Combine(Workspace, ".git", ".env"), denied);
    }

    [Fact]
    public void DeniedFiles_FollowsTheProjectsOwnDenyRules()
    {
        Directory.CreateDirectory(Path.Combine(Workspace, "secrets"));
        File.WriteAllText(Path.Combine(Workspace, "secrets", "key.pem"), "k");
        var security = new SecurityConfig { FileSystemPermissions = new FileSystemPermissions { Deny = ["secrets/**"] } };

        var denied = AcpSandbox.DeniedFiles(Workspace, security, NullLogger.Instance);

        Assert.True(denied.Contains(Path.Combine(Workspace, "secrets")) || denied.Contains(Path.Combine(Workspace, "secrets", "key.pem")));
    }

    [Fact]
    public void SandboxNone_RunsUnsandboxed()
    {
        Assert.Null(AcpSandbox.For(new AcpAgentConfig { Command = "x", Sandbox = "none" }, "Coder", Workspace, null, null, Home));
    }

    [Fact]
    public void WhereTheOsSandboxIsMissing_TheAgentDoesntStart_AndTheErrorNamesTheOptOut()
    {
        if (OsSandbox.Unavailable() is null) return;
        var ex = Assert.Throws<AgentSetupException>(() => AcpSandbox.For(new AcpAgentConfig { Command = "x" }, "Coder", Workspace, null, null, Home));
        Assert.Contains("sandbox: none", ex.Message);
    }

    [Fact]
    public void TheFoldersOfArtifactsTheAgentWrites_AreCreatedAndWritable()
    {
        if (!CanRun) return;
        var brief = Path.Combine(Home, ".fuseraft", "sessions", "proj", "s1", "brief.json");

        var args = AcpSandbox.For(new AcpAgentConfig { Command = "x" }, "Coder", Workspace, null, null, Home, artifacts: [brief])!.BwrapArgs(Workspace);

        Assert.True(Directory.Exists(Path.GetDirectoryName(brief)));
        Assert.Equal("--bind", args[args.IndexOf(Path.GetDirectoryName(brief)!) - 1]);
    }

    [Fact]
    public async Task Linux_AnAgentWritesTheArtifactsItOwns_OutsideTheWorkspace()
    {
        if (!CanRun) return;
        var brief   = Path.Combine(Home, ".fuseraft", "sessions", "proj", "s1", "brief.json");
        var sandbox = AcpSandbox.For(new AcpAgentConfig { Command = "sh" }, "Coder", Workspace, null, null, Home, artifacts: [brief])!;

        await RunAsync(sandbox, Workspace, $"echo '{{}}' > '{brief}'");

        Assert.True(File.Exists(brief));
    }

    [Fact]
    public void Bwrap_HidesWorkspaceSecretsAfterTheWorkspaceBind_AndLetsTheAgentWriteItsState()
    {
        var hidden = new[] { Path.Combine(Workspace, ".env") };
        var args = new OsSandbox(Workspace, network: true, () => [Path.Combine(Home, ".claude"), Path.Combine(Home, ".claude.json")], Home, "", hidden)
            .BwrapArgs(Workspace);

        var env = args.LastIndexOf(Path.Combine(Workspace, ".env"));
        Assert.Equal("/dev/null", args[env - 1]);
        var bind = Enumerable.Range(0, args.Count - 1).Single(i => args[i] == "--bind" && args[i + 1] == Workspace);
        Assert.True(env > bind, "the secret is hidden after the workspace is bound");
        Assert.Equal("--bind", args[args.IndexOf(Path.Combine(Home, ".claude.json")) - 1]);
        Assert.Equal("--bind", args[args.IndexOf(Path.Combine(Home, ".claude")) - 1]);
        Assert.Contains("--share-net", args);
    }

    [Fact]
    public void Seatbelt_DeniesReadsAndWritesOfHiddenWorkspaceFiles()
    {
        var secret  = Path.Combine(Workspace, ".env");
        var profile = new OsSandbox(Workspace, network: true, home: Home, hidden: [secret]).SeatbeltProfile();
        var denyRead  = profile.Split('\n').Single(l => l.StartsWith("(deny file-read*"));
        var denyWrite = profile.Split('\n').Single(l => l.StartsWith("(deny file-write*") && l.Contains(secret));
        Assert.Contains($"(subpath \"{secret}\")", denyRead);
        Assert.Contains($"(subpath \"{secret}\")", denyWrite);
        Assert.True(profile.IndexOf(denyWrite, StringComparison.Ordinal) > profile.IndexOf("(allow file-write*", StringComparison.Ordinal),
            "the deny comes after the workspace's allow, so it wins");
    }

    [Fact]
    public async Task Linux_AnAgentProcessCantReadWorkspaceSecrets_OrWriteOutside_ButWritesTheWorkspaceAndItsState()
    {
        if (!CanRun) return;
        var outside = Path.Combine(_root, "outside.txt");
        var sandbox = AcpSandbox.For(new AcpAgentConfig { Command = "sh" }, "Coder", Workspace, new SecurityConfig(), null, Home)!;

        var output = await RunAsync(sandbox, Workspace,
            "cat .env; cat src/.env.local; grep -r fake-secret . ; " +
            $"echo x > '{outside}'; echo ok > inside.txt; echo s > '{Path.Combine(Home, ".claude", "state")}'; cat src/app.py");

        Assert.DoesNotContain("fake-secret", output);
        Assert.False(File.Exists(outside));
        Assert.Equal("ok\n", File.ReadAllText(Path.Combine(Workspace, "inside.txt")));
        Assert.True(File.Exists(Path.Combine(Home, ".claude", "state")));
        Assert.Contains("print('hi')", output);
    }

    private static async Task<string> RunAsync(OsSandbox sandbox, string cwd, string script)
    {
        var (program, args) = sandbox.Wrap("sh", ["-c", script], cwd);
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return await stdout + await stderr;
    }

    [Theory]
    [InlineData("claude-agent-acp", ".claude")]
    [InlineData("/usr/local/bin/codex-acp", ".codex")]
    [InlineData("gemini", ".gemini")]
    public void AnAgentsMissingStateFolder_IsMade_SoItCanBeBoundWritable(string command, string folder)
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "fresh")).FullName;

        AcpSandbox.MakeStateFolder(command, home, null);

        Assert.True(Directory.Exists(Path.Combine(home, folder)));
        Assert.Single(Directory.GetFileSystemEntries(home));
    }

    [Fact]
    public void AnUnknownAgent_GetsNoFolders_AndAnExistingFolderIsLeftAlone()
    {
        var home = Directory.CreateDirectory(Path.Combine(_root, "fresh")).FullName;
        Directory.CreateDirectory(Path.Combine(home, ".claude"));
        File.WriteAllText(Path.Combine(home, ".claude", "settings.json"), "{}");

        AcpSandbox.MakeStateFolder("/opt/my-agent/bin/agent", home, null);
        AcpSandbox.MakeStateFolder("claude-agent-acp", home, null);

        Assert.Equal([Path.Combine(home, ".claude")], Directory.GetFileSystemEntries(home));
        Assert.True(File.Exists(Path.Combine(home, ".claude", "settings.json")));
    }
}
