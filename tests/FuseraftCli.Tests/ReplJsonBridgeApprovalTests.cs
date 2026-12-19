using Microsoft.Extensions.AI;
using fuseraft.Cli;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Interfaces;

namespace FuseraftCli.Tests;

/// <summary>
/// Covers the JSON-bridge side of /hitl shell-command approval in VS Code webview mode:
/// <see cref="ReplStdinPump.ExtractApproval"/> parsing stdin lines, and
/// <see cref="JsonBridgeHumanApprovalService.PromptShellCommandAsync"/> returning whatever the
/// pump relays. Fixes a bug where <c>ReplCommand.cs</c> always used
/// <see cref="ConsoleHumanApprovalService"/> even under <c>--vscode</c>, so its
/// <c>AnsiConsole</c>/<c>Console.ReadLine</c> prompt was invisible to the webview (non-JSON
/// stdout, and stdin only ever carries the extension's JSON messages) and every shell command
/// silently resolved as denied.
/// </summary>
// Its prompts emit through the process-wide ReplJsonBridge.Writer, which other tests in the collection swap.
[Collection("FuseraftHomeEnv")]
public sealed class ReplJsonBridgeApprovalTests
{
    [Fact]
    public void ExtractApproval_Approved_ReturnsTrue() =>
        Assert.True(ReplStdinPump.ExtractApproval("""{"type":"approval_response","approved":true}"""));

    [Fact]
    public void ExtractApproval_Denied_ReturnsFalse() =>
        Assert.False(ReplStdinPump.ExtractApproval("""{"type":"approval_response","approved":false}"""));

    [Fact]
    public void ExtractApproval_WrongType_DeniesRatherThanMisreadsAsApproval() =>
        Assert.False(ReplStdinPump.ExtractApproval("""{"type":"user_input","text":"yes"}"""));

    [Fact]
    public void ExtractApproval_MalformedJson_DeniesRatherThanThrows() =>
        Assert.False(ReplStdinPump.ExtractApproval("not json at all"));

    [Fact]
    public void ExtractApproval_MissingApprovedField_Denies() =>
        Assert.False(ReplStdinPump.ExtractApproval("""{"type":"approval_response"}"""));

    [Fact]
    public async Task ReadApprovalResponseAsync_Eof_DeniesRatherThanThrows()
    {
        var pump = new ReplStdinPump(new StringReader(string.Empty), () => null);
        pump.Start();

        Assert.False(await pump.ReadApprovalResponseAsync());
    }

    [Fact]
    public async Task PromptShellCommandAsync_RelaysParsedApprovalFromStdin()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":true}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);

        // The prompt opens before the answer arrives, as it does for the panel.
        var asked = service.PromptShellCommandAsync("echo hi");
        pump.Start();
        var allowed = await asked;

        Assert.True(allowed);
    }

    [Fact]
    public async Task PromptShellCommandAsync_DeniedResponse_ReturnsFalse()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":false}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);

        // The prompt opens before the answer arrives, as it does for the panel.
        var asked = service.PromptShellCommandAsync("rm -rf /");
        pump.Start();
        var allowed = await asked;

        Assert.False(allowed);
    }

    [Fact]
    public async Task PromptToolActionAsync_RelaysParsedApprovalFromStdin()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":true}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);

        // The prompt opens before the answer arrives, as it does for the panel.
        var asked = service.PromptToolActionAsync("FileSystem", "write_file", "/tmp/scratch.txt");
        pump.Start();
        var allowed = await asked;

        Assert.True(allowed);
    }

    [Fact]
    public async Task PromptToolActionAsync_DeniedResponse_ReturnsFalse()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":false}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);

        // The prompt opens before the answer arrives, as it does for the panel.
        var asked = service.PromptToolActionAsync("Git", "git_push", "origin main");
        pump.Start();
        var allowed = await asked;

        Assert.False(allowed);
    }

    [Fact]
    public async Task PromptFileWriteAsync_RelaysParsedApprovalFromStdin()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":true}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);

        // The prompt opens before the answer arrives, as it does for the panel.
        var asked = service.PromptFileWriteAsync("write_file", "/tmp/scratch.txt", "old", "new");
        pump.Start();
        var allowed = await asked;

        Assert.True(allowed);
    }

    [Fact]
    public async Task PromptFileWriteAsync_DeniedResponse_ReturnsFalse()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":false}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);

        // The prompt opens before the answer arrives, as it does for the panel.
        var asked = service.PromptFileWriteAsync("patch_file", "/tmp/scratch.txt", "old", "new");
        pump.Start();
        var allowed = await asked;

        Assert.False(allowed);
    }

    // Regression coverage for the actual "Stop button doesn't work" bug: on Windows there's no
    // way to deliver a real SIGINT to a child process, so the extension sends the interrupt as an
    // in-band {"type":"interrupt"} stdin line instead. The old design only read stdin from inside
    // the main turn loop once per turn boundary, so an interrupt line arriving mid-turn just sat
    // unread until the turn finished on its own. These verify the pump acts on it immediately,
    // independently of whatever ReadInputAsync/ReadApprovalResponseAsync are doing.
    [Fact]
    public void IsInterruptLine_RecognisesInterruptMessage() =>
        Assert.True(ReplStdinPump.IsInterruptLine("""{"type":"interrupt"}"""));

    [Fact]
    public void IsInterruptLine_IgnoresOtherMessageTypes() =>
        Assert.False(ReplStdinPump.IsInterruptLine("""{"type":"user_input","text":"hello"}"""));

    [Fact]
    public async Task Pump_CancelsActiveRequest_WhenInterruptArrives()
    {
        using var cts = new CancellationTokenSource();
        var pump = new ReplStdinPump(new StringReader("""{"type":"interrupt"}""" + "\n"), () => cts);
        pump.Start();

        // Poll rather than sleep a fixed amount — the pump races the test on a background task.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!cts.IsCancellationRequested && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(cts.IsCancellationRequested);
    }

    [Fact]
    public async Task Pump_InterruptDoesNotBlockBehindQueuedInputLine()
    {
        // The interrupt line comes FIRST, followed by a normal turn line. If the pump only
        // forwarded raw lines to a single consumer in arrival order (rather than acting on
        // interrupts immediately, out of band), a caller awaiting ReadInputAsync could still
        // observe the right eventual result — so the real assertion is that the interrupt lands
        // without ever having to be read via ReadInputAsync first.
        using var cts = new CancellationTokenSource();
        var input = string.Join('\n',
            """{"type":"interrupt"}""",
            """{"type":"user_input","text":"hello"}""") + "\n";
        var pump = new ReplStdinPump(new StringReader(input), () => cts);
        pump.Start();

        var text = await pump.ReadInputAsync();

        Assert.Equal("hello", text);
        Assert.True(cts.IsCancellationRequested);
    }

    [Theory]
    [InlineData("""{"type":"question_response","answer":" SQLite "}""", "SQLite")]
    [InlineData("""{"type":"question_response","answer":null}""", null)]
    [InlineData("""{"type":"question_response","answer":"  "}""", null)]
    [InlineData("""{"type":"approval_response","approved":true}""", null)]
    [InlineData("not json", null)]
    public void ExtractQuestionAnswer_OnlyANonEmptyStringAnswers(string line, string? expected) =>
        Assert.Equal(expected, ReplStdinPump.ExtractQuestionAnswer(line));

    [Fact]
    public void Questions_AreOffered_OnlyWhenTheExtensionOptsIn()
    {
        var pump = new ReplStdinPump(new StringReader(string.Empty), () => null);

        Assert.False(((fuseraft.Core.Interfaces.IHumanApprovalService)new JsonBridgeHumanApprovalService(pump)).CanAskQuestions);
        Assert.True(new JsonBridgeHumanApprovalService(pump, questions: true).CanAskQuestions);
    }

    [Fact]
    public async Task PromptQuestionAsync_RelaysTheAnswerFromStdin()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"question_response","answer":"SQLite"}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump, questions: true);

        var asked = service.PromptQuestionAsync("Which database?", ["Postgres", "SQLite"], true, CancellationToken.None);
        pump.Start();
        Assert.Equal("SQLite", await asked);
    }

    [Fact]
    public async Task PromptQuestionAsync_Eof_Dismisses()
    {
        var pump = new ReplStdinPump(new StringReader(string.Empty), () => null);
        pump.Start();

        Assert.Null(await new JsonBridgeHumanApprovalService(pump, questions: true)
            .PromptQuestionAsync("Which?", ["A", "B"], true, CancellationToken.None));
    }

    [Theory]
    [InlineData("""{"type":"approval_response","approved":true}""", ApprovalAnswer.Yes)]
    [InlineData("""{"type":"approval_response","approved":false}""", ApprovalAnswer.No)]
    [InlineData("""{"type":"approval_response","approved":true,"answer":"always"}""", ApprovalAnswer.Always)]
    [InlineData("""{"type":"approval_response","approved":false,"answer":"never"}""", ApprovalAnswer.Never)]
    [InlineData("""{"type":"approval_response","approved":false,"answer":"always"}""", ApprovalAnswer.No)]
    [InlineData("""{"type":"approval_response","approved":true,"answer":"never"}""", ApprovalAnswer.Yes)]
    [InlineData("""{"type":"approval_response","answer":"always"}""", ApprovalAnswer.No)]
    [InlineData("""{"type":"approval_response","approved":true,"answer":"sometimes"}""", ApprovalAnswer.Yes)]
    [InlineData("not json", ApprovalAnswer.No)]
    public void ExtractApprovalAnswer_AnswerOnlyWidensWhatApprovedSays(string line, ApprovalAnswer expected) =>
        Assert.Equal(expected, ReplStdinPump.ExtractApprovalAnswer(line));

    [Fact]
    public async Task An_offer_rides_on_the_request_and_never_comes_back()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":false,"answer":"never"}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);
        var events = new StringWriter();
        var saved = ReplJsonBridge.Writer;
        ReplJsonBridge.Writer = events;
        try
        {
            var asked = service.PromptShellCommandAsync("git push",
                new ApprovalOffer(Always: "commands using git", Never: "commands using git", Reason: "pushes to a remote"));
            pump.Start();

            Assert.Equal(ApprovalAnswer.Never, await asked);
        }
        finally { ReplJsonBridge.Writer = saved; }

        using var request = System.Text.Json.JsonDocument.Parse(events.ToString());
        Assert.Equal("commands using git", request.RootElement.GetProperty("always").GetString());
        Assert.Equal("commands using git", request.RootElement.GetProperty("never").GetString());
        Assert.Equal("pushes to a remote", request.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task The_request_names_the_tool_call_it_is_for()
    {
        var pump = new ReplStdinPump(
            new StringReader("""{"type":"approval_response","approved":true}""" + "\n"), () => null);
        var service = new JsonBridgeHumanApprovalService(pump);
        var events = new StringWriter();
        var saved = ReplJsonBridge.Writer;
        ReplJsonBridge.Writer = events;
        try
        {
            CallContext.Set(new FunctionInvocationContext { CallContent = new FunctionCallContent("call-7", "shell_run") });
            var asked = service.PromptShellCommandAsync("git push", ApprovalOffer.None);
            pump.Start();
            Assert.Equal(ApprovalAnswer.Yes, await asked);
        }
        finally
        {
            CallContext.Set(null);
            ReplJsonBridge.Writer = saved;
        }

        using var request = System.Text.Json.JsonDocument.Parse(events.ToString());
        Assert.Equal("call-7", request.RootElement.GetProperty("callId").GetString());
    }

    // FunctionInvokingChatClient sets the call it's running for the tool; this sets it the same way.
    private sealed class CallContext : FunctionInvokingChatClient
    {
        private CallContext() : base(null!) { }
        public static void Set(FunctionInvocationContext? context) => CurrentContext = context;
    }
}
