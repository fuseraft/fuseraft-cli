using Microsoft.Extensions.AI;
using fuseraft.Infrastructure.Context;

namespace FuseraftCli.Tests;

public sealed class ContextMeterTests
{
    private const string Main = "repl";

    private static ChatMessage Call(string id, string tool, string path) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, tool, new Dictionary<string, object?> { ["path"] = path })]);

    private static ChatMessage Result(string id, string text) =>
        new(ChatRole.Tool, [new FunctionResultContent(id, text)]);

    private static ChatMessage Shell(string id, string command) =>
        new(ChatRole.Assistant, [new FunctionCallContent(id, "shell_run", new Dictionary<string, object?> { ["command"] = command })]);

    // Stores the history and sends it unchanged.
    private static void Request(ContextMeter meter, List<ChatMessage> history, string? cause = null)
    {
        meter.ObserveStored(Main, history);
        meter.ObserveSent(Main, history, cause);
    }

    private static List<ChatMessage> Without(List<ChatMessage> history, string callId) =>
        [.. history.Where(m => !m.Contents.Any(c => c is FunctionResultContent r && r.CallId == callId
                                                  || c is FunctionCallContent f && f.CallId == callId))];

    [Fact]
    public void Refetch_SameContentAfterCut_IsCounted()
    {
        var meter = new ContextMeter();
        var content = "class Foo {}" + new string('x', 3000);
        var history = new List<ChatMessage> { new(ChatRole.User, "fix Foo"), Call("c1", "read_file", "src/Foo.cs"), Result("c1", content) };
        Request(meter, history);

        var trimmed = Without(history, "c1");
        Request(meter, trimmed);

        trimmed.AddRange([Call("c2", "read_file", "src/Foo.cs"), Result("c2", content)]);
        Request(meter, trimmed);

        var e = meter.Snapshot();
        Assert.Equal(1, e.Refetches);
        Assert.Equal(1, e.EvictionsByKind[ContextCutKind.Dropped]);
        Assert.True(e.RefetchTokens > 700);
    }

    [Fact]
    public void Refetch_ChangedContent_IsNotCounted()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", "old body") };
        Request(meter, history);

        var trimmed = Without(history, "c1");
        Request(meter, trimmed);
        trimmed.AddRange([Call("c2", "read_file", "a.cs"), Result("c2", "new body")]);
        Request(meter, trimmed);

        Assert.Equal(0, meter.Snapshot().Refetches);
    }

    [Fact]
    public void Refetch_WithoutCut_IsNotCounted()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", "body") };
        Request(meter, history);
        history.AddRange([Call("c2", "read_file", "a.cs"), Result("c2", "body")]);
        Request(meter, history);

        Assert.Equal(0, meter.Snapshot().Refetches);
    }

    [Fact]
    public void Shortened_InRequest_IsAnEviction()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", new string('x', 900)) };
        Request(meter, history);

        meter.ObserveStored(Main, history);
        meter.ObserveSent(Main, [Call("c1", "read_file", "a.cs"), Result("c1", "[RESULT ELIDED]")]);

        var e = meter.Snapshot();
        Assert.Equal(1, e.Evictions);
        Assert.Equal(1, e.EvictionsByKind[ContextCutKind.Shortened]);
        Assert.Equal(225, e.EvictedTokens);
    }

    [Fact]
    public void Omitted_FromRequest_IsAnEviction()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", "body"), new(ChatRole.User, "next") };
        Request(meter, history);

        meter.ObserveStored(Main, history);
        meter.ObserveSent(Main, [new ChatMessage(ChatRole.User, "next")]);

        Assert.Equal(1, meter.Snapshot().EvictionsByKind[ContextCutKind.Omitted]);
    }

    [Fact]
    public void Eviction_IsCountedOnce()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", "body") };
        Request(meter, history);
        var trimmed = Without(history, "c1");
        Request(meter, trimmed);
        Request(meter, trimmed);

        Assert.Equal(1, meter.Snapshot().Evictions);
    }

    [Fact]
    public void Resent_CountsEverySendAfterTheFirst()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", new string('x', 300)) };
        Request(meter, history);
        Request(meter, history);
        Request(meter, history);

        var e = meter.Snapshot();
        Assert.Equal(3, e.Requests);
        Assert.Equal(150, e.ResentTokens);
    }

    [Fact]
    public void Unreferenced_ExcludesResultsNamedLater()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage>
        {
            Call("c1", "read_file", "src/Used.cs"),   Result("c1", new string('u', 300)),
            Call("c2", "read_file", "src/Unused.cs"), Result("c2", new string('n', 300)),
        };
        Request(meter, history);
        history.Add(new ChatMessage(ChatRole.Assistant, "The bug is in Used.cs, line 4."));
        Request(meter, history);

        var e = meter.Snapshot();
        Assert.Equal(150, e.ResentTokens);
        Assert.Equal(75, e.UnreferencedResentTokens);
    }

    [Fact]
    public void Unreferenced_ReplyNamingTheClass_CountsAsReference()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "src/Context/ContextMeter.cs"), Result("c1", new string('m', 400)) };
        Request(meter, history);
        history.Add(new ChatMessage(ChatRole.Assistant, "ContextMeter is reached through the tracker."));
        Request(meter, history);

        Assert.Equal(0, meter.Snapshot().UnreferencedResentTokens);
    }

    [Fact]
    public void Unreferenced_ShortStem_IsNotAnAnchor()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "src/app.py"), Result("c1", new string('m', 400)) };
        Request(meter, history);
        history.Add(new ChatMessage(ChatRole.Assistant, "The app starts fine."));
        Request(meter, history);

        Assert.Equal(100, meter.Snapshot().UnreferencedResentTokens);
    }

    [Fact]
    public void Unreferenced_IgnoresResultsWithoutPaths()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Shell("c1", "dotnet test"), Result("c1", new string('t', 300)) };
        Request(meter, history);
        Request(meter, history);

        var e = meter.Snapshot();
        Assert.Equal(75, e.ResentTokens);
        Assert.Equal(0, e.UnreferencedResentTokens);
    }

    [Fact]
    public void Offload_AndRetrieval_AreCounted()
    {
        var meter = new ContextMeter();
        var stub = "[result offloaded — 90,000 chars stored to artifact store]\n" +
                   "Tool: shell_run | dotnet test\nArtifact: abc123def456\n" +
                   "Full result: /home/u/.fuseraft/sessions/s/tool-artifacts/abc123def456.txt\n" +
                   "Read sections of that file with read_file (startLine/maxLines), or search it with grep_file, rather than running the tool again.";
        var history = new List<ChatMessage> { Shell("c1", "dotnet test"), Result("c1", stub) };
        Request(meter, history);

        history.AddRange([
            Call("c2", "grep_file", "/home/u/.fuseraft/sessions/s/tool-artifacts/abc123def456.txt"),
            Result("c2", new string('e', 600)),
        ]);
        Request(meter, history);

        var e = meter.Snapshot();
        Assert.Equal(1, e.Offloads);
        Assert.True(e.OffloadedTokens > 22_000);
        Assert.Equal(1, e.Retrievals);
        Assert.Equal(150, e.RetrievalTokens);
    }

    [Fact]
    public void Retrieval_OfASearchsSavedMatches_IsCounted()
    {
        var meter = new ContextMeter();
        var search = "[RESULTS] 100 match(es) in 3 file(s) (showing the first 100 of 400; all 400 are saved at " +
                     "/home/u/.fuseraft/sessions/s/tool-results/9c2e66ef0e19.txt — read or grep that file rather than searching again)\n\n/src/A.cs\n  L1: x";
        var history = new List<ChatMessage> { Shell("c1", "search"), Result("c1", search) };
        Request(meter, history);
        history.AddRange([Call("c2", "read_file", "/home/u/.fuseraft/sessions/s/tool-results/9c2e66ef0e19.txt"), Result("c2", new string('m', 400))]);
        Request(meter, history);

        var e = meter.Snapshot();
        Assert.Equal(1, e.Retrievals);
        Assert.Equal(0, e.Offloads);
    }

    [Fact]
    public void Offload_ParsesSizeInAnyCulture()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage>
        {
            Shell("c1", "ls"), Result("c1", "[result offloaded — 90.000 chars stored to artifact store]\nFull result: /x/abc.txt"),
            Shell("c2", "ls -l"), Result("c2", "[result offloaded — 90 000 chars stored to artifact store]\nFull result: /x/def.txt"),
        };
        Request(meter, history);

        Assert.True(meter.Snapshot().OffloadedTokens > 44_000);
    }

    [Fact]
    public void Conversations_AreSeparate()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", "body") };
        meter.ObserveStored("repl", history);
        meter.ObserveSent("repl", history);

        // A subagent's conversation never saw c1, so its absence there is no cut.
        var other = new List<ChatMessage> { new(ChatRole.User, "explore") };
        meter.ObserveStored("repl/run1", other);
        meter.ObserveSent("repl/run1", other);

        Assert.Equal(0, meter.Snapshot().Evictions);
    }

    [Fact]
    public void Usage_AndPrefixBreaks_Accumulate()
    {
        var meter = new ContextMeter();
        Request(meter, [new ChatMessage(ChatRole.User, "hi")], cause: "history");
        Request(meter, [new ChatMessage(ChatRole.User, "hi")], cause: "history");
        meter.ObserveUsage(1000, 800, 100);
        meter.ObserveUsage(1000, 600, 0);

        var e = meter.Snapshot();
        Assert.Equal(2, e.PrefixBreaks["history"]);
        Assert.Equal(0.7, e.CacheHitRate!.Value, 3);
        Assert.Equal(100, e.CacheWriteTokens);
    }

    [Fact]
    public void EndTurn_ReturnsDeltaAndTotals()
    {
        var meter = new ContextMeter();
        meter.ObserveUsage(1000, 500, 0);
        meter.EndTurn();
        meter.ObserveUsage(400, 400, 0);

        var (turn, session) = meter.EndTurn();
        Assert.Equal(400, turn.PromptTokens);
        Assert.Equal(1.0, turn.CacheHitRate);
        Assert.Equal(1400, session.PromptTokens);
    }

    [Fact]
    public void Reset_ForgetsEverything()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "a.cs"), Result("c1", "body") };
        Request(meter, history);
        meter.Reset();

        // A new chat's first request doesn't cut what the old chat had.
        Request(meter, [new ChatMessage(ChatRole.User, "new chat")]);

        var e = meter.Snapshot();
        Assert.Equal(1, e.Requests);
        Assert.Equal(0, e.Evictions);
    }

    [Fact]
    public void Entries_AreBounded()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage>();
        for (var i = 0; i < ContextMeter.MaxEntriesPerConversation + 50; i++)
            history.AddRange([Call($"c{i}", "read_file", $"f{i}.cs"), Result($"c{i}", "x")]);
        Request(meter, history);
        Request(meter, history);

        // The oldest entries were forgotten, so their sends aren't counted as resends.
        Assert.Equal(ContextMeter.MaxEntriesPerConversation / 4, meter.Snapshot().ResentTokens);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Idle_CountsFromTheLastRequest()
    {
        var time = new ManualTime();
        var meter = new ContextMeter(time);
        Assert.Null(meter.Idle);

        Request(meter, [new ChatMessage(ChatRole.User, "hi")]);
        time.Now += TimeSpan.FromMinutes(7);
        Assert.Equal(TimeSpan.FromMinutes(7), meter.Idle);

        meter.Reset();
        Assert.Null(meter.Idle);
    }

    [Fact]
    public void Retrieval_SpillPathWithASpace_IsCounted()
    {
        var meter = new ContextMeter();
        var path = @"C:\Users\John Doe\.fuseraft\sessions\s\tool-results\abcdef123456.txt";
        var history = new List<ChatMessage>
        {
            Shell("c1", "search"),
            Result("c1", $"[RESULTS] 100 match(es) (showing the first 100 of 400; all 400 are saved at {path} — read or grep that file)"),
        };
        Request(meter, history);
        history.AddRange([Call("c2", "read_file", path), Result("c2", "matches")]);
        Request(meter, history);
        Assert.Equal(1, meter.Snapshot().Retrievals);
    }

    [Fact]
    public void Usage_AfterAPauseOnAnUnchangedPrefix_TeachesTheCacheLifetime()
    {
        var time = new ManualTime();
        var lifetimes = new CacheLifetimes();
        var meter = new ContextMeter(time) { Lifetimes = lifetimes };
        var history = new List<ChatMessage> { new(ChatRole.User, "hi") };

        meter.ObserveStored("c", history);
        meter.ObserveSent("c", history);
        meter.ObserveUsage(10_000, 0, 10_000, "c", "m");
        for (var i = 0; i < 2; i++)
        {
            time.Now += TimeSpan.FromMinutes(12);
            meter.ObserveSent("c", history);
            meter.ObserveUsage(10_000, 9_000, 0, "c", "m");
        }
        Assert.Equal(TimeSpan.FromMinutes(12), lifetimes.TtlFor("m"));

        // A rewritten prefix misses the cache whatever its age, so it teaches nothing.
        for (var i = 0; i < 2; i++)
        {
            time.Now += TimeSpan.FromMinutes(3);
            meter.ObserveSent("c", history, prefixChangeCause: "history");
            meter.ObserveUsage(10_000, 0, 0, "c", "m");
        }
        Assert.Equal(TimeSpan.FromMinutes(12), lifetimes.TtlFor("m"));
    }

    [Theory]
    [InlineData(1_000, 0)]      // under the provider's cacheable minimum
    [InlineData(10_000, 2_000)] // only the tools or system prompt cached
    public void Usage_ThatSaysNothingAboutTheCache_TeachesNothing(long prompt, long cached)
    {
        var time = new ManualTime();
        var lifetimes = new CacheLifetimes();
        lifetimes.Observe("m", TimeSpan.FromSeconds(5), warm: true);
        var meter = new ContextMeter(time) { Lifetimes = lifetimes };
        var history = new List<ChatMessage> { new(ChatRole.User, "hi") };
        meter.ObserveStored("c", history);
        meter.ObserveSent("c", history);
        for (var i = 0; i < 3; i++)
        {
            time.Now += TimeSpan.FromMinutes(2);
            meter.ObserveSent("c", history);
            meter.ObserveUsage(prompt, cached, 0, "c", "m");
        }
        Assert.Null(lifetimes.For("m").ColdAfter);
    }

    [Fact]
    public void OutOfLastRequest_TracksTheLatestRequest_MainConversationsOnly()
    {
        var meter = new ContextMeter();
        var history = new List<ChatMessage> { Call("c1", "read_file", "src/A.cs"), Result("c1", new string('a', 400)) };
        Request(meter, history);
        Assert.Empty(meter.OutOfLastRequest());

        meter.ObserveStored(Main, history);
        meter.ObserveSent(Main, [history[0], Result("c1", "[shortened]")]);
        Assert.Contains("c1", meter.OutOfLastRequest());

        Request(meter, history);
        Assert.Empty(meter.OutOfLastRequest());

        var sub = new List<ChatMessage> { Call("s1", "read_file", "src/B.cs"), Result("s1", new string('b', 400)) };
        meter.ObserveStored("repl/run1", sub);
        meter.ObserveSent("repl/run1", [sub[0]]);
        Assert.Empty(meter.OutOfLastRequest());
    }
}
