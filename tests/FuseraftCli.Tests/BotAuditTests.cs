using fuseraft.Cli.Bots;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

[Collection("FuseraftHomeEnv")]
public sealed class BotAuditTests : IDisposable
{
    private readonly BotTestHome _home = new();

    public void Dispose() => _home.Dispose();

    private BotStore Logged(int lines)
    {
        _home.Bot("ops", enable: false);
        var store = _home.Store("ops");
        for (var i = 1; i <= lines; i++)
            BotAudit.Append(store, new BotAuditEntry
            {
                At = DateTimeOffset.UnixEpoch.AddMinutes(i), Event = BotAuditEvents.Allowed,
                Request = new("shell_command", null, null, $"echo {i}"), Rule = "allow: shell: echo",
            });
        return store;
    }

    private static List<string> Lines(BotStore store) => [.. File.ReadAllLines(BotAudit.PathFor(store))];

    private static void Write(BotStore store, IEnumerable<string> lines) => File.WriteAllLines(BotAudit.PathFor(store), lines);

    [Fact]
    public void An_untouched_log_checks_out_and_reads_back_in_order()
    {
        var store = Logged(3);

        var check = BotAudit.Verify(store);

        Assert.True(check.Intact, check.Problem);
        Assert.Equal(3, check.Lines);
        Assert.Equal(BotAudit.Head(store).Hash, check.Head);
        Assert.Equal([1L, 2, 3], BotAudit.Read(store).Select(e => e.Seq));
        Assert.Equal(BotAudit.Genesis, BotAudit.Read(store)[0].Prev);
        Assert.Equal("echo 2", BotAudit.Read(store)[1].Request!.Subject);
    }

    [Fact]
    public void Changing_a_line_is_caught_at_that_line()
    {
        var store = Logged(3);
        var lines = Lines(store);
        lines[1] = lines[1].Replace("echo 2", "echo X");
        Write(store, lines);

        var check = BotAudit.Verify(store);

        Assert.False(check.Intact);
        Assert.Contains("Line 2 is a line that was changed", check.Problem);
        Assert.Equal(1, check.Lines);
    }

    [Fact]
    public void Removing_or_reordering_lines_is_caught()
    {
        var store = Logged(3);
        var lines = Lines(store);

        Write(store, [lines[0], lines[2]]);
        Assert.Contains("Line 2 is a line missing or moved", BotAudit.Verify(store).Problem);

        Write(store, [lines[1], lines[0], lines[2]]);
        Assert.Contains("Line 1 is a line missing or moved", BotAudit.Verify(store).Problem);
    }

    [Fact]
    public void Cutting_the_log_short_or_rewriting_it_is_caught_against_a_head_kept_elsewhere()
    {
        var store = Logged(3);
        var head  = BotAudit.Head(store).Hash;
        Assert.True(BotAudit.Verify(store, head).Intact);

        Write(store, Lines(store).Take(2));
        Assert.True(BotAudit.Verify(store).Intact);
        Assert.Contains("cut short or rewritten", BotAudit.Verify(store, head).Problem);

        File.Delete(BotAudit.PathFor(store));
        BotAudit.Append(store, new BotAuditEntry { At = DateTimeOffset.UtcNow, Event = BotAuditEvents.Wake, Detail = "nothing to see" });
        Assert.True(BotAudit.Verify(store).Intact);
        Assert.Contains("cut short or rewritten", BotAudit.Verify(store, head).Problem);
    }

    [Fact]
    public void An_earlier_head_is_still_found_after_more_lines_are_added()
    {
        var store = Logged(2);
        var head  = BotAudit.Head(store).Hash;
        BotAudit.Append(store, new BotAuditEntry { At = DateTimeOffset.UtcNow, Event = BotAuditEvents.Wake, Detail = "manual" });

        Assert.True(BotAudit.Verify(store, head).Intact);
        Assert.True(BotAudit.Verify(store, BotAudit.Short(head).ToUpperInvariant()).Intact);
        Assert.False(BotAudit.Verify(store, head[..6]).Intact);
    }

    [Fact]
    public void Enabling_and_answering_are_logged_with_who_did_it()
    {
        var bot   = _home.Bot("ops", "tools: ['*']\napprovals: { allow: [write_file], deny: ['shell: rm'], ask: ['shell: gh release'], approvers: { 'shell: gh release': [owner, sam] } }");
        var store = _home.Store("ops");
        var item  = store.AddToInbox(new BotInboxItem { Kind = BotInboxKinds.Approval, Request = new("shell_command", null, null, "make deploy"), CreatedAt = DateTimeOffset.UtcNow });

        BotInboxResolver.Resolve(bot, store, "approve", item.Id, null, always: false, "alice (token web)", out _);

        var log = BotAudit.Read(store);
        Assert.Equal(BotAuditEvents.Enabled, log[0].Event);
        Assert.Equal("tester", log[0].By);
        Assert.Contains("deny shell: rm", log[0].Detail);
        Assert.Contains("approvers shell: gh release: owner sam", log[0].Detail);
        Assert.Equal(BotAuditEvents.Approved, log[1].Event);
        Assert.Equal("once", log[1].Rule);
        Assert.Equal("alice (token web)", log[1].By);
        Assert.Equal("make deploy", log[1].Request!.Subject);
        Assert.True(BotAudit.Verify(store).Intact);
    }
}
