using fuseraft.Cli;

namespace FuseraftCli.Tests;

public class ExecApprovalServiceTests
{
    [Theory]
    [InlineData(null, ExecApproveMode.ReadOnly)]
    [InlineData("read-only", ExecApproveMode.ReadOnly)]
    [InlineData("EDITS", ExecApproveMode.Edits)]
    [InlineData(" all ", ExecApproveMode.All)]
    public void Parse_KnownModes(string? value, ExecApproveMode expected) =>
        Assert.Equal(expected, ExecApprovalService.Parse(value));

    [Fact]
    public void Parse_Unknown_IsNull() => Assert.Null(ExecApprovalService.Parse("yes"));

    [Fact]
    public async Task ReadOnly_RefusesEverything_AndRecordsIt()
    {
        var svc = new ExecApprovalService(ExecApproveMode.ReadOnly);

        Assert.False(await svc.PromptShellCommandAsync("rm a.txt"));
        Assert.False(await svc.PromptFileWriteAsync("write_file", "/p/b.txt", "", "bye"));
        Assert.False(await svc.PromptToolActionAsync("Git", "git_commit", "msg"));

        Assert.Equal(["shell_run: rm a.txt", "write_file: /p/b.txt", "git_commit: msg"], svc.Denied);
    }

    [Fact]
    public async Task Edits_AllowsFileChanges_NotShellOrGit()
    {
        var svc = new ExecApprovalService(ExecApproveMode.Edits);

        Assert.True(await svc.PromptFileWriteAsync("patch_file", "/p/a.cs", "a", "b"));
        Assert.True(await svc.PromptToolActionAsync("FileSystem", "delete_file", "/p/x"));
        Assert.False(await svc.PromptShellCommandAsync("dotnet test"));
        Assert.False(await svc.PromptToolActionAsync("Http", "http_post", "https://example.com"));
        Assert.Equal(2, svc.Denied.Count);
    }

    [Fact]
    public async Task All_AllowsEverything()
    {
        var svc = new ExecApprovalService(ExecApproveMode.All);

        Assert.True(await svc.PromptShellCommandAsync("dotnet test"));
        Assert.True(await svc.PromptToolActionAsync("Git", "git_push", "origin"));
        Assert.Empty(svc.Denied);
    }

    [Fact]
    public async Task NeverAsksQuestionsOrApprovesRoutes()
    {
        IHumanApprovalServiceProbe probe = new(new ExecApprovalService(ExecApproveMode.All));
        Assert.False(probe.CanAsk);
        Assert.False(await probe.Service.PromptRouteApprovalAsync("k", "a", "b"));
    }

    private sealed record IHumanApprovalServiceProbe(fuseraft.Core.Interfaces.IHumanApprovalService Service)
    {
        public bool CanAsk => Service.CanAskQuestions;
    }

    [Fact]
    public async Task LongDetail_IsShortenedInDenials()
    {
        var svc = new ExecApprovalService(ExecApproveMode.ReadOnly);
        await svc.PromptShellCommandAsync(new string('x', 500));
        Assert.EndsWith("…", svc.Denied[0]);
        Assert.True(svc.Denied[0].Length < 220);
    }
}
