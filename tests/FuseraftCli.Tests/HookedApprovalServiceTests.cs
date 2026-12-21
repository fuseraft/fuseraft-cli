using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models.Config;

namespace FuseraftCli.Tests;

public sealed class HookedApprovalServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fuseraft-test-{Guid.NewGuid():N}");

    public HookedApprovalServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private sealed class AlwaysService : IHumanApprovalService
    {
        public Task<string?> PromptContinueAsync() => Task.FromResult<string?>(null);
        public Task<string?> PromptRedirectAsync(string agentName) => Task.FromResult<string?>(null);
        public Task<string?> PromptValidatorStuckAsync(string a, string v, int n, string e) => Task.FromResult<string?>(null);
        public Task<string?> PromptBlockerResolutionAsync(string a, string m) => Task.FromResult<string?>(null);
        public Task<bool> PromptRouteApprovalAsync(string k, string s, string t) => Task.FromResult(true);
        public Task<string?> PromptPostSessionAsync() => Task.FromResult<string?>(null);
        public Task<bool> PromptShellCommandAsync(string command) => Task.FromResult(false);
        public Task<bool> PromptToolActionAsync(string plugin, string action, string detail) => Task.FromResult(false);
        public Task<bool> PromptFileWriteAsync(string action, string path, string o, string n) => Task.FromResult(false);
        public Task<ApprovalAnswer> PromptShellCommandAsync(string command, ApprovalOffer offer) => Task.FromResult(ApprovalAnswer.Always);
        public Task<ApprovalAnswer> PromptToolActionAsync(string p, string a, string d, ApprovalOffer offer) => Task.FromResult(ApprovalAnswer.Never);
        public Task<ApprovalAnswer> PromptFileWriteAsync(string a, string p, string o, string n, ApprovalOffer offer) => Task.FromResult(ApprovalAnswer.Always);
        public bool CanAskQuestions => true;
    }

    [Fact]
    public async Task Answers_PassThroughUnchanged_IncludingAlwaysAndNever()
    {
        IHumanApprovalService service = new HookedApprovalService(new AlwaysService());

        Assert.Equal(ApprovalAnswer.Always, await service.PromptShellCommandAsync("ls", ApprovalOffer.None));
        Assert.Equal(ApprovalAnswer.Never, await service.PromptToolActionAsync("Git", "push", "", ApprovalOffer.None));
        Assert.Equal(ApprovalAnswer.Always, await service.PromptFileWriteAsync("write", "a.txt", "", "x", ApprovalOffer.None));
        Assert.True(service.CanAskQuestions);
    }

    [Fact]
    public async Task AQuestion_RunsTheApprovalRequestedHook()
    {
        if (OperatingSystem.IsWindows()) return;
        var seen = Path.Combine(_dir, "asked.json");
        var script = ExecutableScript.Write(Path.Combine(_dir, "asked.sh"), $"cat > '{seen}.tmp' && mv '{seen}.tmp' '{seen}'\n");
        var service = new HookedApprovalService(new AlwaysService())
        {
            Hooks = new ReplHooks(new HooksConfig { ApprovalRequested = [new HookCommand { Command = [script] }] }, _dir, "s", _ => { }),
        };

        await ((IHumanApprovalService)service).PromptShellCommandAsync("make deploy", ApprovalOffer.None);

        for (var i = 0; i < 100 && !File.Exists(seen); i++) await Task.Delay(50);
        var text = File.ReadAllText(seen);
        Assert.Contains("approval-requested", text);
        Assert.Contains("make deploy", text);
    }
}
