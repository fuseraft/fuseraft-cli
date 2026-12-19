using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;

namespace FuseraftCli.Tests;

/// <summary>
/// A skill installed, edited or removed between turns reaches the model as a note after the user's message, and the
/// chat's tools and system prompt follow the library (<see cref="ReplSessionContext.SyncSkills"/>,
/// <see cref="ReplSessionContext.UpdateSkillCatalogAsync"/>).
/// </summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplTurnSkillNoticeTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"fuseraft-skillnote-{Guid.NewGuid():N}");
    private readonly string _skills;
    private readonly List<ReplSessionContext> _contexts = [];

    public ReplTurnSkillNoticeTests()
    {
        _skills = Path.Combine(_home, "skills");
        Directory.CreateDirectory(_skills);
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        foreach (var c in _contexts) { c.Emitter.Dispose(); c.Factory.Dispose(); }
        try { Directory.Delete(_home, recursive: true); } catch { /* best effort */ }
    }

    private void WriteSkill(string name, string description = "Does a thing.")
    {
        var dir = Path.Combine(_skills, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: \"{description}\"\n---\n\nSteps.");
    }

    private async Task<ReplSessionContext> NewContext(RecordingClient? client = null, fuseraft.Core.Models.Config.UserConfig? userCfg = null)
    {
        var library = await ReplSkillLibrary.CreateAsync(new RecordingClient(), NullLoggerFactory.Instance, [_skills], null, CancellationToken.None);
        var tools = new Dictionary<string, List<AIFunction>>();
        if (library.Tools.Count > 0) tools["Skills"] = [.. library.Tools];
        var events = Path.Combine(_home, $"events-{Guid.NewGuid():N}.jsonl");
        var systemPrompt = "sys" + (library.Catalog is { } c ? "\n\n" + c : string.Empty) + "\n\nmemory";
        var ctx = new ReplSessionContext(
            cwd: _home, sessionId: "skillnote", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: userCfg, client: client ?? new RecordingClient(), factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(),
            emitter: new EventEmitter(events), eventsPath: events,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(_home, "mem")),
            toolsByCategory: tools, systemPrompt: systemPrompt, pendingSave: false, adaptiveTrimTracker: new())
        {
            SkillLibrary = library,
            Skills = library.Skills,
            SkillsCatalogInPrompt = library.Catalog,
        };
        ctx.JsonMode = true;
        _contexts.Add(ctx);
        return ctx;
    }

    private static Task Turn(ReplSessionContext ctx, string input) =>
        ReplTurn.ExecuteAsync(ctx, input, isStepRequest: false, capturePlan: false, activeStep: null, CancellationToken.None);

    [Fact]
    public async Task ASkillInstalledBetweenTurns_IsNotedAfterTheUsersMessage_Once()
    {
        WriteSkill("alpha");
        var client = new RecordingClient();
        var ctx = await NewContext(client);
        await Turn(ctx, "first");
        Assert.DoesNotContain(client.Requests[^1], m => m.Text.Contains("your skills changed"));

        WriteSkill("beta", "Use when checking beta.");
        await Turn(ctx, "second");

        var sent = client.Requests[^1];
        var user = sent.FindLastIndex(m => m.Role == ChatRole.User && m.Text == "second");
        Assert.Contains("`beta`: Use when checking beta.", sent[user + 1].Text);
        Assert.Equal(user + 2, sent.Count);
        Assert.Equal("sys", sent[0].Text[..3]);
        Assert.DoesNotContain("beta", sent[0].Text);

        await Turn(ctx, "third");
        Assert.Single(client.Requests[^1], m => m.Text.Contains("your skills changed"));
    }

    [Fact]
    public async Task TheFirstSkillInAChatWithNone_AddsTheSkillTools()
    {
        var ctx = await NewContext();
        Assert.False(ctx.ToolsByCategory.ContainsKey("Skills"));

        WriteSkill("alpha");
        await ctx.RefreshSkillsAsync(CancellationToken.None);

        Assert.Contains(ctx.ChatOptions!.Tools!, t => t.Name == "load_skill");
        Assert.Equal(["alpha"], ctx.Skills.Select(s => s.Frontmatter.Name));
        Assert.Equal(["alpha"], ctx.LineReader.SkillSlugs);
    }

    [Fact]
    public async Task ANewChat_ListsTheCurrentSkillsInItsSystemPrompt_WithoutANote()
    {
        WriteSkill("alpha");
        var ctx = await NewContext();
        WriteSkill("beta", "Use when checking beta.");

        await ReplCommands.HandleAsync(ctx, "/clear", string.Empty, CancellationToken.None);

        var system = ctx.History[0].Text;
        Assert.Contains("Use when checking beta.", system);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(system, "<available_skills>"));
        Assert.EndsWith("memory", system);
        Assert.Null(ctx.SkillLibrary!.TakeModelNotice());
    }

    [Fact]
    public async Task ANewChat_DropsTheCatalog_WhenTheLastSkillIsGone()
    {
        WriteSkill("alpha");
        var ctx = await NewContext();
        Directory.Delete(Path.Combine(_skills, "alpha"), recursive: true);

        await ReplCommands.HandleAsync(ctx, "/clear", string.Empty, CancellationToken.None);

        Assert.Equal("sys\n\nmemory", ctx.History[0].Text);
    }

    [Fact]
    public async Task Clear_CuratesTheChatItEnds_InTheBackground()
    {
        var ctx = await NewContext(userCfg: new() { SkillCuration = new() { Enabled = true } });
        await Turn(ctx, "do the thing");
        var ended = ctx.SessionId;

        await ReplCommands.HandleAsync(ctx, "/clear", string.Empty, CancellationToken.None);
        Assert.NotNull(ctx.CurationTask);
        await ctx.CurationTask;
        ctx.Emitter.Dispose();

        var log = File.ReadAllText(ctx.EventsPath);
        Assert.Contains($"\"skill_curation_complete\"", log);
        Assert.Contains($"\"session\":\"{ended}\"", log);
    }

    [Fact]
    public async Task Clear_WithCurationOff_CuratesNothing()
    {
        var ctx = await NewContext();
        await Turn(ctx, "do the thing");

        await ReplCommands.HandleAsync(ctx, "/clear", string.Empty, CancellationToken.None);

        Assert.Null(ctx.CurationTask);
    }

    private sealed class RecordingClient : IChatClient
    {
        public List<List<ChatMessage>> Requests { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add([.. messages]);
            await Task.Yield();
            yield return new ChatResponseUpdate
            {
                Role     = ChatRole.Assistant,
                Contents = [new TextContent("Done."), new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 })],
            };
        }

        public object? GetService(Type t, object? k = null) => null;
        public void Dispose() { }
    }
}
