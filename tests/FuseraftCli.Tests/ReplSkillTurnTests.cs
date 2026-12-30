using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using fuseraft.Cli.Commands.Repl;
using fuseraft.Core;
using fuseraft.Core.Images;
using fuseraft.Core.Models.Session;
using fuseraft.Infrastructure.Chat;
using fuseraft.Infrastructure.KeyStore;

namespace FuseraftCli.Tests;

/// <summary>
/// <see cref="ReplTurn.BuildSkillTurnAsync"/>: what a <c>$skill args</c> line sends. The words after the slug get
/// the same @ mentions and images as any message; the skill's own body is never scanned for them.
/// </summary>
[Collection("FuseraftHomeEnv")]
public sealed class ReplSkillTurnTests : IDisposable
{
    private readonly string? _originalHome = Environment.GetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar);
    private readonly string _root = Directory.CreateTempSubdirectory("fuseraft-skillturn-").FullName;
    private readonly List<ReplSessionContext> _contexts = [];
    private readonly List<string> _reads = [];

    public ReplSkillTurnTests()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, Path.Combine(_root, "home"));
        File.WriteAllText(Path.Combine(_root, "notes.md"), "the notes\n");
        File.WriteAllText(Path.Combine(_root, "body.md"), "named only by the skill\n");
        File.WriteAllBytes(Path.Combine(_root, "shot.png"), ImageAttachmentsTests.Png(64));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(FuseraftPaths.HomeOverrideEnvVar, _originalHome);
        foreach (var c in _contexts) { c.Emitter.Dispose(); c.Factory.Dispose(); }
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private sealed class NonInvocableStubChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Building a skill turn should never call the model.");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Building a skill turn should never call the model.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private async Task<AgentSkill> Skill(string body, string frontmatter = "")
    {
        var dir = Path.Combine(_root, "skills", "review");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "SKILL.md"), $"---\nname: review\ndescription: Review a change.\n{frontmatter}---\n\n{body}");
        var result = await ReplSkillsLoader.BuildAsync(new NonInvocableStubChatClient(), NullLoggerFactory.Instance,
            [Path.Combine(_root, "skills")], skillsConfig: null, CancellationToken.None);
        return Assert.Single(result.Skills);
    }

    private ReplSessionContext NewContext()
    {
        var events = Path.Combine(_root, "events.jsonl");
        List<AIFunction> files =
        [
            AIFunctionFactory.Create((string path) => { _reads.Add(path); return "1 | " + File.ReadAllText(Path.Combine(_root, path)).Trim(); }, "read_file"),
        ];
        var ctx = new ReplSessionContext(
            cwd: _root, sessionId: "skill-turn", startedAt: DateTime.UtcNow,
            modelId: "test-model", modelConfig: new() { ModelId = "test-model" },
            userCfg: null, client: new NonInvocableStubChatClient(), factory: new ChatClientFactory(),
            keyStore: new UnavailableKeyStore(),
            emitter: new EventEmitter(events), eventsPath: events,
            memoryStore: MemoryStore.CreateForTest(Path.Combine(_root, "mem")),
            toolsByCategory: new() { ["FileSystem"] = files }, systemPrompt: "sys", pendingSave: false, adaptiveTrimTracker: new());
        ctx.JsonMode = true;
        _contexts.Add(ctx);
        return ctx;
    }

    [Fact]
    public async Task Args_mentioning_a_file_attach_it_after_the_skill_and_the_words()
    {
        var skill = await Skill("## Steps\n1. Review it.");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "check @notes.md --strict", [], CancellationToken.None);

        Assert.Contains("1. Review it.", turn.Input);
        Assert.EndsWith("\n\nARGUMENTS: check @notes.md --strict", turn.Input);
        Assert.Equal(["notes.md"], _reads);
        Assert.Contains("<file path=\"notes.md\">\n1 | the notes\n</file>", turn.Mentioned);
        Assert.Empty(turn.Attachments);
    }

    [Fact]
    public async Task The_skill_body_is_never_scanned_for_mentions_or_images()
    {
        var skill = await Skill("Read @body.md, look at @shot.png, compare with @{upstream}.");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "go", [], CancellationToken.None);

        Assert.Empty(_reads);
        Assert.Null(turn.Mentioned);
        Assert.Empty(turn.Attachments);
    }

    [Fact]
    public async Task Images_named_in_the_args_join_the_ones_the_panel_sent()
    {
        var skill = await Skill("Describe the screen.");
        ImageAttachments.TryCreate([.. ImageAttachmentsTests.Png(80)], "pasted.png", out var pasted, out _);

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "what's wrong in @shot.png", [pasted!], CancellationToken.None);

        Assert.Equal(2, turn.Attachments.Count);
        Assert.Same(pasted, turn.Attachments[0]);
        Assert.Null(turn.Mentioned);
    }

    [Fact]
    public async Task No_args_sends_the_skill_alone()
    {
        var skill = await Skill("## Steps\n1. Review it.");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "", [], CancellationToken.None);

        Assert.Equal(await skill.GetContentAsync(CancellationToken.None), turn.Input);
        Assert.Null(turn.Mentioned);
        Assert.Empty(turn.Attachments);
    }

    [Fact]
    public async Task A_placeholder_takes_the_words_so_they_are_not_repeated()
    {
        var skill = await Skill("Review PR $ARGUMENTS carefully.");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "418", [], CancellationToken.None);

        Assert.Contains("Review PR 418 carefully.", turn.Input);
        Assert.DoesNotContain("ARGUMENTS:", turn.Input);
    }

    [Fact]
    public async Task Without_placeholders_the_words_follow_as_arguments_and_replay_as_typed()
    {
        var skill = await Skill("## Steps\n1. Review it.");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "the tax fix", [], CancellationToken.None);

        Assert.EndsWith("\n\nARGUMENTS: the tax fix", turn.Input);
        Assert.Equal("$review the tax fix", ReplReplay.AsTyped(turn.Input));
    }

    [Fact]
    public async Task Indexes_and_names_come_from_the_skill()
    {
        var skill = await Skill("Compare $0 with $base.", "arguments: [old, base]\n");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "main dev", [], CancellationToken.None);

        Assert.Contains("Compare main with dev.", turn.Input);
    }

    [Fact]
    public async Task No_args_empties_the_placeholders()
    {
        var skill = await Skill("Review PR $ARGUMENTS now.");

        var turn = await ReplTurn.BuildSkillTurnAsync(NewContext(), skill, "", [], CancellationToken.None);

        Assert.Contains("Review PR  now.", turn.Input);
    }

    [Fact]
    public async Task The_hint_is_read_from_the_frontmatter()
    {
        Assert.Equal("<pr>", ReplSkillHints.For(await Skill("x", "argument-hint: <pr>\n")));
        Assert.Equal("<pr>", ReplSkillHints.For(await Skill("x", "metadata:\n  argument-hint: <pr>\n")));
        Assert.Null(ReplSkillHints.For(await Skill("y")));
    }

    private static ChatMessage Typed(string text) => ReplTurn.BuildUserMessage(text, null, typed: "$review 418");

    [Fact]
    public void The_typed_line_survives_a_save_and_replays_as_typed()
    {
        var restored = ReplSerializedMessage.From(Typed("---\nname: review\n---\nReview PR 418.")).Restore()!;

        Assert.Equal("$review 418", ReplSerializedMessage.TypedOf(restored));
        var turn = Assert.Single(ReplReplay.BuildTranscript([restored, new ChatMessage(ChatRole.Assistant, "ok")]).Turns);
        Assert.Equal("$review 418", turn.User);
    }

    [Fact]
    public void A_message_without_a_typed_line_saves_none() =>
        Assert.Null(ReplSerializedMessage.From(new ChatMessage(ChatRole.User, "hi")).Typed);

    // The typed line is kept beside the message: a provider sent it would see a different request and miss its cache.
    [Fact]
    public async Task The_typed_line_never_reaches_Anthropic()
    {
        Assert.Equal(await AnthropicBody(new ChatMessage(ChatRole.User, "Review PR 418.")), await AnthropicBody(Typed("Review PR 418.")));
    }

    [Fact]
    public async Task The_typed_line_never_reaches_an_OpenAI_compatible_server()
    {
        Assert.Equal(await OpenAiBody(new ChatMessage(ChatRole.User, "Review PR 418.")), await OpenAiBody(Typed("Review PR 418.")));
    }

    private static async Task<string> AnthropicBody(ChatMessage message)
    {
        var handler = new BodyHandler("""{"id":"m","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}""");
        using var client = new AnthropicPromptCachingChatClient(new Anthropic.SDK.AnthropicClient("test-key", new HttpClient(handler)), "claude-test");
        await client.GetResponseAsync([message], new ChatOptions { MaxOutputTokens = 10 });
        return handler.Body!;
    }

    private static async Task<string> OpenAiBody(ChatMessage message)
    {
        var handler = new BodyHandler("""{"id":"c","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""");
        var openAi = new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("test-key"),
            new OpenAI.OpenAIClientOptions { Endpoint = new Uri("http://localhost/v1"), Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(new HttpClient(handler)) });
        using var client = openAi.GetChatClient("m").AsIChatClient();
        await client.GetResponseAsync([message]);
        return handler.Body!;
    }

    private sealed class BodyHandler(string reply) : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(reply, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
