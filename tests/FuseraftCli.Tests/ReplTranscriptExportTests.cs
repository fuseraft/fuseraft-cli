using fuseraft.Cli.Commands.Repl;
using fuseraft.Core.Models.Session;
using Microsoft.Extensions.AI;

namespace FuseraftCli.Tests;

public sealed class ReplTranscriptExportTests
{
    private static readonly DateTimeOffset Saved = new(2026, 12, 2, 22, 41, 3, TimeSpan.FromHours(-6));

    private static string Render(params ChatMessage[] history) =>
        ReplTranscriptExport.Render(history, "test-model", "abc123", "/work", Saved);

    private static ChatMessage Call(string id, string name, string? text = null, Dictionary<string, object?>? args = null) =>
        new(ChatRole.Assistant, [.. text is null ? Array.Empty<AIContent>() : [new TextContent(text)], new FunctionCallContent(id, name, args)]);

    private static ChatMessage Result(string id, object? result) => new(ChatRole.Tool, [new FunctionResultContent(id, result)]);

    [Fact]
    public void The_header_names_the_session_and_the_system_prompt_is_left_out()
    {
        var md = Render(new(ChatRole.System, "SECRET PROMPT"), new(ChatRole.User, "hi"), new(ChatRole.Assistant, "hello"));

        Assert.Contains("- **Session:** abc123", md);
        Assert.Contains("- **Model when saved:** test-model", md);
        Assert.Contains("- **Directory:** /work", md);
        Assert.Contains("- **Saved:** 2026-12-02 22:41:03 -06:00", md);
        Assert.DoesNotContain("SECRET PROMPT", md);
        Assert.Contains("## You\n\nhi\n\n## Assistant\n\nhello\n", md.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_tool_call_shows_its_arguments_and_result_under_the_reply_that_made_it()
    {
        var md = Render(
            new(ChatRole.User, "check vlc"),
            Call("c1", "shell_run", "I'll look.", new() { ["command"] = "flatpak list" }),
            Result("c1", "VLC org.videolan.vlc"),
            new(ChatRole.Assistant, "It's a Flatpak.")).ReplaceLineEndings("\n");

        Assert.Contains("I'll look.\n\n**↳ shell_run** · ✓\n\nArguments:\n\n```\ncommand: flatpak list\n```\n\nResult:\n\n```\nVLC org.videolan.vlc\n```\n\nIt's a Flatpak.", md);
    }

    [Fact]
    public void Assistant_messages_with_only_tool_calls_leave_no_empty_blocks_and_share_one_heading()
    {
        var md = Render(
            new(ChatRole.User, "go"),
            Call("c1", "read_file"), Result("c1", "a"),
            Call("c2", "read_file"), Result("c2", "b"),
            new(ChatRole.Assistant, ""),
            new(ChatRole.Assistant, "done"));

        Assert.Single(md.Split("## Assistant").Skip(1));
        Assert.Equal(2, md.Split("**↳ read_file**").Length - 1);
        Assert.DoesNotContain("\n\n\n", md.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void A_failed_call_says_so_and_a_call_without_a_result_says_it_did_not_finish()
    {
        var md = Render(
            new(ChatRole.User, "go"),
            Call("c1", "shell_which"), Result("c1", "[NOT FOUND] 'vlc' is not in PATH."),
            Call("c2", "shell_run"));

        Assert.Contains("**↳ shell_which** · ✗ failed", md);
        Assert.Contains("**↳ shell_run** · no result: the call didn't finish", md);
    }

    [Fact]
    public void A_long_result_shows_its_start_and_says_how_much_that_is()
    {
        var md = Render(new(ChatRole.User, "go"), Call("c1", "shell_run"),
            Result("c1", string.Join('\n', Enumerable.Range(1, 100).Select(i => $"line {i}"))));

        Assert.Contains("Result (first 20 of 100 lines):", md);
        Assert.Contains("line 20\n```", md.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("line 21", md);
    }

    [Fact]
    public void A_command_is_shown_whole_where_a_result_that_long_would_be_cut()
    {
        var command = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"echo {i}"));

        var md = Render(new(ChatRole.User, "go"), Call("c1", "shell_run", args: new() { ["command"] = command }), Result("c1", "ok"));

        Assert.Contains("echo 40", md);
        Assert.DoesNotContain("Arguments (first", md);
    }

    [Theory]
    [InlineData(20, null)]
    [InlineData(25, null)]
    [InlineData(26, "first 20 of 26 lines")]
    public void Text_only_a_little_over_the_limit_is_shown_whole(int lines, string? note)
    {
        var text = string.Join('\n', Enumerable.Range(1, lines).Select(i => $"l{i}"));

        Assert.Equal(note, ReplTranscriptExport.Cut(text, ReplTranscriptExport.ResultLimit).Note);
    }

    [Fact]
    public void A_cut_by_characters_never_splits_a_surrogate_pair()
    {
        var text = new string('a', ReplTranscriptExport.ResultLimit.Chars - 1) + "😀" + new string('b', 2000);

        var (shown, note) = ReplTranscriptExport.Cut(text, ReplTranscriptExport.ResultLimit);

        Assert.False(char.IsHighSurrogate(shown[^1]));
        Assert.StartsWith($"first {shown.Length:N0} of", note);
    }

    [Fact]
    public void Backticks_in_a_result_cannot_close_its_block()
    {
        Assert.Equal("````", ReplTranscriptExport.Fence("a ``` b"));
        Assert.Equal("```", ReplTranscriptExport.Fence("no ticks"));
    }

    [Fact]
    public void Messages_fuseraft_wrote_itself_are_labelled_and_a_compaction_summary_is_marked()
    {
        var md = Render(
            new(ChatRole.User, ReplCommands.CompactedContextPrefix + "\nWe found the codec was missing."),
            new(ChatRole.User, "go on"),
            new(ChatRole.Assistant, ""),
            new(ChatRole.User, ReplTurn.EmptyReplyCorrectionPrefix + " Try again."),
            new(ChatRole.Assistant, "Done.")).ReplaceLineEndings("\n");

        Assert.Contains("## Earlier conversation, compacted", md);
        Assert.Contains("> We found the codec was missing.", md);
        Assert.Contains("## fuseraft, to the model\n\n> " + ReplTurn.EmptyReplyCorrectionPrefix, md);
        Assert.Contains("## You\n\ngo on", md);
    }

    [Fact]
    public void Save_writes_UTF8_without_a_byte_order_mark_into_a_new_directory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"fuseraft-save-{Guid.NewGuid():N}");
        try
        {
            var path = Path.Combine(dir, "nested", "t.md");

            ReplTranscriptExport.Save(path, "# é");

            Assert.Equal("# é"u8.ToArray(), File.ReadAllBytes(path));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Editor_context_shows_after_what_the_user_wrote_and_is_labelled()
    {
        var md = Render(new ChatMessage(ChatRole.User, "The file open in the user's editor: src/a.cs.\n\nWhy does this fail?")).ReplaceLineEndings("\n");

        Assert.Contains("## You\n\nWhy does this fail?\n\n_Sent with it from the editor:_\n\n> The file open in the user's editor: src/a.cs.\n", md);
    }

    [Fact]
    public void The_chat_title_heads_the_transcript_when_there_is_one()
    {
        Assert.StartsWith("# Check VLC plays H.264\n", ReplTranscriptExport.Render([], "m", "id", "/w", Saved, "Check VLC\nplays H.264").ReplaceLineEndings("\n"));
        Assert.StartsWith("# fuseraft REPL transcript\n", ReplTranscriptExport.Render([], "m", "id", "/w", Saved, "  ").ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Reasoning_in_the_history_is_quoted_before_the_reply_it_led_to()
    {
        var md = Render(
            new(ChatRole.User, "why?"),
            new(ChatRole.Assistant, [new TextReasoningContent("First, think.\nThen answer."), new TextContent("Because.")])).ReplaceLineEndings("\n");

        Assert.Contains("## Assistant\n\n_Reasoning:_\n\n> First, think.\n> Then answer.\n\nBecause.", md);
    }

    [Fact]
    public void Kept_reasoning_reaches_a_resumed_chat_by_its_anchor()
    {
        var call = Call("c1", "shell_run", "Looking.");
        var reply = new ChatMessage(ChatRole.Assistant, "Done.");
        var kept = new Dictionary<string, ReplReasoningEntry>
        {
            [ReplReasoningStore.AnchorOf(call)!]  = new() { Anchor = "call:c1", Text = "Need a shell." },
            [ReplReasoningStore.AnchorOf(reply)!] = new() { Anchor = "x", Redacted = true },
        };

        var md = ReplTranscriptExport.Render([new(ChatRole.User, "go"), call, Result("c1", "ok"), reply], "m", "s", "/w", Saved, reasoning: kept)
            .ReplaceLineEndings("\n");

        Assert.Contains("_Reasoning:_\n\n> Need a shell.\n\nLooking.", md);
        Assert.Contains("_Reasoning: redacted by the provider._\n\nDone.", md);
    }

    [Fact]
    public void ASkillTurn_ShowsWhatWasTyped_ThenTheTextItWasSentAs()
    {
        var md = Render(ReplTurn.BuildUserMessage("Review PR 418.", null, typed: "$review 418"), new ChatMessage(ChatRole.Assistant, "ok"));

        Assert.Contains("## You\n\n$review 418\n\n_Sent as the skill's instructions:_\n\n> Review PR 418.", md.ReplaceLineEndings("\n"));
    }
}
