using System.Text.Json.Nodes;
using fuseraft.Infrastructure.Agents.Acp;

namespace FuseraftCli.Tests;

public sealed class AuditChainFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fuseraft-chain-" + Guid.NewGuid().ToString("N")[..8]);
    private string ChainPath => Path.Combine(_dir, "s1", "audit-chain.jsonl");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private List<JsonObject> Entries() => [.. File.ReadAllLines(ChainPath).Select(l => JsonNode.Parse(l)!.AsObject())];

    [Fact]
    public void Append_LinksEachEntryToThePreviousOne_WithTheHashVerifyRecomputes()
    {
        AuditChainFile.Append(ChainPath, "a", "ToolCallBlocked:Read:x", "deny");
        AuditChainFile.Append(ChainPath, "a", "ToolCallBlocked:Bash:y", "deny");

        var entries = Entries();
        Assert.Equal([0L, 1L], entries.Select(e => e["seq"]!.GetValue<long>()));
        Assert.Equal("", entries[0]["previous_hash"]!.GetValue<string>());
        Assert.Equal(entries[0]["hash"]!.GetValue<string>(), entries[1]["previous_hash"]!.GetValue<string>());
        foreach (var e in entries)
            Assert.Equal(e["hash"]!.GetValue<string>(), AuditChainFile.Hash(e["seq"]!.GetValue<long>(), e["timestamp"]!.GetValue<DateTimeOffset>(),
                e["agent_id"]!.GetValue<string>(), e["action"]!.GetValue<string>(), e["decision"]!.GetValue<string>(), e["previous_hash"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Append_FromManyWritersAtOnce_KeepsOneUnbrokenChain()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => AuditChainFile.Append(ChainPath, "a", $"act{i}", "deny"))));

        var entries = Entries();
        Assert.Equal(Enumerable.Range(0, 20).Select(i => (long)i), entries.Select(e => e["seq"]!.GetValue<long>()));
        for (var i = 1; i < entries.Count; i++)
            Assert.Equal(entries[i - 1]["hash"]!.GetValue<string>(), entries[i]["previous_hash"]!.GetValue<string>());
    }

    [Fact]
    public void StandalonePath_IsASessionFolderNamedAfterClaudesSession() =>
        Assert.EndsWith(Path.Combine("claude-abc123", "audit-chain.jsonl"), AuditChainFile.StandalonePath("/repo", "abc-123"));
}
