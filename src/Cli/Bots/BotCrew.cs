using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using fuseraft.Core;
using fuseraft.Core.Bots;

namespace fuseraft.Cli.Bots;

/// <summary>The lease on the project's remote: who runs the crew, until when, and where its bots' triggers stand.</summary>
internal sealed class CrewLease
{
    public string HolderId { get; set; } = string.Empty;
    public string Holder { get; set; } = string.Empty;
    public DateTimeOffset RenewedAt { get; set; }
    public int TtlMinutes { get; set; } = 30;
    public bool Released { get; set; }
    public Dictionary<string, CrewLeaseBot> Bots { get; set; } = [];
    /// <summary>The crew's work items, so whoever runs the crew next carries on with them; null from a fuseraft before 1.55.0.</summary>
    public List<WorkItem>? Items { get; set; }

    public DateTimeOffset ExpiresAt => Released ? RenewedAt : RenewedAt.AddMinutes(TtlMinutes);
}

internal sealed class CrewLeaseBot
{
    public bool Paused { get; set; }
    public Dictionary<string, BotTriggerState> Triggers { get; set; } = [];
}

/// <summary>What this machine last saw of the lease, so a tick goes to the remote only when it has to.</summary>
internal sealed class CrewLocal
{
    public bool LeaseOff { get; set; }
    public string? Sha { get; set; }
    public string? HolderId { get; set; }
    public string? Holder { get; set; }
    public DateTimeOffset? RenewedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
    public DateTimeOffset? PrunedAt { get; set; }
}

public enum CrewStanding
{
    /// <summary>No lease: no remote, or the lease is turned off here.</summary>
    Local,
    /// <summary>This machine holds the lease and runs the crew.</summary>
    Mine,
    /// <summary>Another machine holds a live lease; this one stands by.</summary>
    Theirs,
    /// <summary>The remote couldn't be read or written, so nothing wakes.</summary>
    Unavailable,
}

internal sealed record CrewStatus(
    CrewStanding Standing,
    string? Holder = null,
    DateTimeOffset? RenewedAt = null,
    DateTimeOffset? ExpiresAt = null,
    string? Problem = null,
    string? TookOverFrom = null,
    bool LeaseOff = false,
    bool Acquired = false);

/// <summary>The claims made before a wake: won, already someone else's, or not made at all (the remote failed).</summary>
internal sealed record CrewClaims(IReadOnlySet<string> Won, IReadOnlySet<string> Taken, IReadOnlyList<string> Problems);

/// <summary>
/// Runs a project's crew on one machine at a time. The machine that runs it holds a lease, a ref on the project's
/// <c>origin</c> remote, renewed while it ticks; the others stand by and take over when it lapses. The lease carries
/// where each bot's triggers stand, so the next machine starts where the last one stopped. Each event a wake acts on is
/// claimed first, with a ref that can only be created once, so two machines never act on the same one.
/// </summary>
internal sealed class BotCrew
{
    public const string LeaseRef  = "refs/fuseraft/crew/lease";
    public const string ClaimsRef = "refs/fuseraft/crew/claims";
    public const string Remote    = "origin";
    public static readonly TimeSpan Ttl        = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RenewEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan NobodyRecheck = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);

    private readonly string _root;
    private readonly BotCommandRunner _git;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _write = new(1, 1);
    private string? _label;

    public BotCrew(string projectRoot, BotCommandRunner? git = null, Func<DateTimeOffset>? clock = null,
        string? holderId = null, string? holderLabel = null)
    {
        _root    = Path.GetFullPath(projectRoot);
        _git     = git ?? Git;
        _now     = clock ?? (() => DateTimeOffset.UtcNow);
        HolderId = holderId ?? LoadHolderId();
        _label   = holderLabel;
    }

    /// <summary>This fuseraft home's id in the lease. Each home is its own holder, even two on one machine.</summary>
    public string HolderId { get; }

    public string LocalPath => Path.Combine(FuseraftPaths.GlobalRoot, "bots", FuseraftPaths.ProjectSlug(_root), "crew.json");

    public CrewLocal LoadLocal() => BotStore.Read<CrewLocal>(LocalPath) ?? new CrewLocal();

    private void SaveLocal(CrewLocal local)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        BotStore.WriteAtomic(LocalPath, JsonSerializer.Serialize(local, BotStore.Json));
    }

    /// <summary>Turns the lease off or on for this project on this machine: off, the crew runs here without coordinating.</summary>
    public void SetLeaseOff(bool off)
    {
        var local = LoadLocal();
        local.LeaseOff = off;
        if (off) local.HolderId = local.Holder = null;
        SaveLocal(local);
    }

    /// <summary>
    /// Makes sure of this machine's standing before a tick: renews a lease it holds, takes one that's free or lapsed,
    /// and otherwise stands by. Without <paramref name="refresh"/> a recent answer is reused; with
    /// <paramref name="take"/> a live lease is taken over.
    /// </summary>
    public async Task<CrewStatus> EnsureAsync(IReadOnlyList<BotDefinition> bots, CancellationToken ct,
        bool refresh = false, bool take = false)
    {
        var local = LoadLocal();
        if (local.LeaseOff) return new CrewStatus(CrewStanding.Local, LeaseOff: true);
        if (!await HasRemoteAsync(ct)) return new CrewStatus(CrewStanding.Local);

        var now = _now();
        if (!refresh && !take)
        {
            // Between renewals a tick costs one ls-remote: an unchanged lease is still where it was, and a release or a
            // takeover shows up at the next tick, on this machine whether it runs the crew or stands by.
            var mine   = local.HolderId == HolderId && local.RenewedAt + RenewEvery > now;
            var theirs = local.HolderId is not null && local.HolderId != HolderId && local.ExpiresAt > now;
            if ((mine || theirs) && local.Sha is not null && await RemoteShaAsync(ct) == local.Sha)
            {
                local.CheckedAt = now;
                SaveLocal(local);
                return new CrewStatus(mine ? CrewStanding.Mine : CrewStanding.Theirs, local.Holder, local.RenewedAt, local.ExpiresAt);
            }
        }

        await _write.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var (sha, lease, problem) = await ReadAsync(ct);
                if (problem is not null) return new CrewStatus(CrewStanding.Unavailable, Problem: problem);

                now = _now();
                if (lease is not null && lease.HolderId != HolderId && lease.ExpiresAt > now && !take)
                {
                    Remember(lease, sha, now);
                    MergeItems(lease);
                    return new CrewStatus(CrewStanding.Theirs, lease.Holder, lease.RenewedAt, lease.ExpiresAt);
                }

                var tookFrom = lease is not null && lease.HolderId != HolderId && !string.IsNullOrEmpty(lease.HolderId) ? lease : null;
                if (tookFrom is not null) Import(tookFrom, bots);

                var next = await ComposeAsync(lease, bots, released: false, ct);
                var push = await PushLeaseAsync(next, sha, ct);
                if (push.Ok)
                {
                    var wasMine = lease is { Released: false } && lease.HolderId == HolderId;
                    Remember(next, push.Sha, now);
                    if (!take) await PruneIfDueAsync(bots, ct);
                    return new CrewStatus(CrewStanding.Mine, next.Holder, next.RenewedAt, next.ExpiresAt,
                        TookOverFrom: tookFrom is null ? null : $"{tookFrom.Holder}{(tookFrom.Released ? " (released)" : "")}",
                        Acquired: !wasMine);
                }
                if (!push.Conflict) return new CrewStatus(CrewStanding.Unavailable, Problem: push.Problem);
            }
            return new CrewStatus(CrewStanding.Unavailable, Problem: "the lease kept changing while this machine tried to update it");
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>
    /// Where this machine stands for something a person asked for here (a wake, a chat): never takes the lease, and
    /// goes to the remote only when what it last saw is stale.
    /// </summary>
    public async Task<CrewStatus> StandingAsync(CancellationToken ct, bool refresh = false)
    {
        var local = LoadLocal();
        if (local.LeaseOff) return new CrewStatus(CrewStanding.Local, LeaseOff: true);
        if (!await HasRemoteAsync(ct)) return new CrewStatus(CrewStanding.Local);

        var now = _now();
        if (!refresh && Fresh(local, now))
            return new CrewStatus(local.HolderId == HolderId ? CrewStanding.Mine : CrewStanding.Theirs,
                local.Holder, local.RenewedAt, local.ExpiresAt);
        // Nobody held it a moment ago: something that asks often doesn't go to the remote each time to hear that again.
        if (!refresh && local.HolderId is null && local.CheckedAt + NobodyRecheck > now)
            return new CrewStatus(CrewStanding.Local);

        var (sha, lease, problem) = await ReadAsync(ct);
        if (problem is not null) return new CrewStatus(CrewStanding.Unavailable, Problem: problem);
        now = _now();
        if (lease is null || lease.ExpiresAt <= now)
        {
            Forget(now);
            return new CrewStatus(CrewStanding.Local, lease?.Holder, lease?.RenewedAt, lease?.ExpiresAt);
        }
        Remember(lease, sha, now);
        return new CrewStatus(lease.HolderId == HolderId ? CrewStanding.Mine : CrewStanding.Theirs,
            lease.Holder, lease.RenewedAt, lease.ExpiresAt);
    }

    /// <summary>Gives the crew up: the lease lapses now, keeping where the triggers stand for whoever runs it next.</summary>
    public async Task<CrewStatus> ReleaseAsync(IReadOnlyList<BotDefinition> bots, CancellationToken ct)
    {
        if (!await HasRemoteAsync(ct)) return new CrewStatus(CrewStanding.Local);
        await _write.WaitAsync(ct);
        try
        {
            var (sha, lease, problem) = await ReadAsync(ct);
            if (problem is not null) return new CrewStatus(CrewStanding.Unavailable, Problem: problem);
            if (lease is null || lease.HolderId != HolderId)
                return new CrewStatus(lease is null || lease.ExpiresAt <= _now() ? CrewStanding.Local : CrewStanding.Theirs,
                    lease?.Holder, lease?.RenewedAt, lease?.ExpiresAt);

            var next = await ComposeAsync(lease, bots, released: true, ct);
            var push = await PushLeaseAsync(next, sha, ct);
            if (!push.Ok) return new CrewStatus(CrewStanding.Unavailable, Problem: push.Problem);
            Forget();
            return new CrewStatus(CrewStanding.Local, next.Holder, next.RenewedAt, next.ExpiresAt);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>
    /// Claims events before a wake acts on them. A claim is a ref that can only be created once, so of two machines
    /// claiming the same event, one wins.
    /// </summary>
    public async Task<CrewClaims> ClaimAsync(IEnumerable<string> claimIds, CancellationToken ct)
    {
        var won      = new HashSet<string>();
        var taken    = new HashSet<string>();
        var problems = new List<string>();
        var ids      = claimIds.Distinct().ToList();
        if (ids.Count == 0) return new CrewClaims(won, taken, problems);

        var tree = await EmptyTreeAsync(ct);
        var results = await Task.WhenAll(ids.Select(async id =>
        {
            var commit = await CommitAsync(tree, JsonSerializer.Serialize(new { holder = await LabelAsync(ct), at = _now() }), ct);
            if (commit.Problem is not null) return (id, Ok: false, Conflict: false, commit.Problem);
            var push = await PushAsync(commit.Sha!, $"{ClaimsRef}/{id}", "", ct);
            return (id, push.Ok, push.Conflict, push.Problem);
        }));
        foreach (var (id, ok, conflict, problem) in results)
        {
            if (ok) won.Add(id);
            else if (conflict) taken.Add(id);
            else problems.Add(problem ?? "the claim couldn't be pushed");
        }
        return new CrewClaims(won, taken, problems.Distinct().ToList());
    }

    /// <summary>The claim for one item a trigger fired for: the bot, a hash of the trigger, and the item's id.</summary>
    public static string ClaimId(string bot, string triggerKey, string itemId) =>
        $"{bot}/{TriggerHash(triggerKey)}/{new string([.. itemId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')])}";

    private static string TriggerHash(string triggerKey) =>
        Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(triggerKey)))[..10];

    // A claim is only needed until the lease records the trigger past it: then no machine sees that item as new again.
    private async Task PruneIfDueAsync(IReadOnlyList<BotDefinition> bots, CancellationToken ct)
    {
        var local = LoadLocal();
        if (local.PrunedAt + PruneEvery > _now()) return;
        local.PrunedAt = _now();
        SaveLocal(local);

        var (code, output) = await _git("git", ["ls-remote", Remote, $"{ClaimsRef}/*"], _root, ct);
        if (code != 0) return;
        var states = bots.ToDictionary(b => b.Name, b => new BotStore(_root, b.Name).LoadState());
        var stale  = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var refName = line.Split('\t').ElementAtOrDefault(1)?.Trim();
            if (refName is null || !refName.StartsWith(ClaimsRef + "/", StringComparison.Ordinal)) continue;
            var parts = refName[(ClaimsRef.Length + 1)..].Split('/');
            if (parts.Length != 3) continue;
            if (!states.TryGetValue(parts[0], out var state)) continue;
            if (IsBehind(state, parts[1], parts[2])) stale.Add(refName);
        }
        foreach (var batch in stale.Chunk(50))
            await _git("git", ["push", "--quiet", Remote, .. batch.Select(r => ":" + r)], _root, ct);
    }

    internal static bool IsBehind(BotState state, string hash, string itemId)
    {
        var trigger = state.Triggers.FirstOrDefault(t => TriggerHash(t.Key) == hash);
        if (trigger.Key is null) return false;
        if (trigger.Key.StartsWith("cron:", StringComparison.Ordinal))
            return trigger.Value.LastFiredAt is { } fired && string.CompareOrdinal(CronSlot(fired), itemId) >= 0;
        return long.TryParse(itemId, out var id) && long.TryParse(trigger.Value.Cursor, out var cursor) && id <= cursor;
    }

    /// <summary>A cron firing's id: its scheduled time, so every machine names the same firing the same way.</summary>
    public static string CronSlot(DateTimeOffset at) => at.UtcDateTime.ToString("yyyyMMddHHmm", System.Globalization.CultureInfo.InvariantCulture);

    private static bool Fresh(CrewLocal local, DateTimeOffset now) =>
        local.HolderId is not null && local.ExpiresAt > now && local.CheckedAt + RenewEvery > now;

    private void Remember(CrewLease lease, string? sha, DateTimeOffset now)
    {
        var local = LoadLocal();
        local.Sha       = sha;
        local.HolderId  = lease.HolderId;
        local.Holder    = lease.Holder;
        local.RenewedAt = lease.RenewedAt;
        local.ExpiresAt = lease.ExpiresAt;
        local.CheckedAt = now;
        SaveLocal(local);
    }

    private void Forget(DateTimeOffset? checkedAt = null)
    {
        var local = LoadLocal();
        local.HolderId = local.Holder = local.Sha = null;
        local.RenewedAt = local.ExpiresAt = null;
        local.CheckedAt = checkedAt;
        SaveLocal(local);
    }

    // A machine standing by mirrors the crew's items, so `fuseraft work` there shows where the work stands.
    private void MergeItems(CrewLease lease)
    {
        if (lease.Items is { Count: > 0 } items) new WorkItemStore(_root, _now).Merge(items);
    }

    // Taking over: each bot's triggers start where the last machine had them, and a bot paused there stays paused.
    private void Import(CrewLease lease, IReadOnlyList<BotDefinition> bots)
    {
        MergeItems(lease);
        foreach (var bot in bots)
        {
            if (!lease.Bots.TryGetValue(bot.Name, out var entry)) continue;
            new BotStore(_root, bot.Name).UpdateState(s =>
            {
                foreach (var (key, trigger) in entry.Triggers) s.Triggers[key] = trigger;
                s.Paused = entry.Paused;
            });
        }
    }

    private async Task<CrewLease> ComposeAsync(CrewLease? previous, IReadOnlyList<BotDefinition> bots, bool released, CancellationToken ct)
    {
        var lease = new CrewLease
        {
            HolderId   = HolderId,
            Holder     = await LabelAsync(ct),
            RenewedAt  = _now(),
            TtlMinutes = (int)Ttl.TotalMinutes,
            Released   = released,
            // A bot that isn't enabled here keeps what the last machine recorded, for whoever runs it next.
            Bots       = previous?.Bots is { } kept ? new(kept) : [],
        };
        var items = new WorkItemStore(_root, _now);
        if (previous?.Items is { Count: > 0 } carried && previous.HolderId == HolderId) items.Merge(carried);
        var forLease = items.ForLease();
        lease.Items = forLease.Count > 0 ? forLease : previous?.Items;
        foreach (var bot in bots)
        {
            var state = new BotStore(_root, bot.Name).LoadState();
            lease.Bots[bot.Name] = new CrewLeaseBot { Paused = state.Paused, Triggers = new(state.Triggers) };
        }
        return lease;
    }

    private async Task<string?> RemoteShaAsync(CancellationToken ct)
    {
        var (code, output) = await _git("git", ["ls-remote", Remote, LeaseRef], _root, ct);
        return code == 0 ? output.Split('\t', 2)[0].Trim() : null;
    }

    private async Task<bool> HasRemoteAsync(CancellationToken ct) =>
        (await _git("git", ["remote", "get-url", Remote], _root, ct)).ExitCode == 0;

    private async Task<(string? Sha, CrewLease? Lease, string? Problem)> ReadAsync(CancellationToken ct)
    {
        var (code, output) = await _git("git", ["ls-remote", Remote, LeaseRef], _root, ct);
        if (code != 0) return (null, null, $"couldn't reach {Remote}: {FirstLine(output)}");
        var sha = output.Split('\t', 2)[0].Trim();
        if (sha.Length == 0) return (null, null, null);

        (code, output) = await _git("git", ["fetch", "--quiet", "--no-tags", "--no-write-fetch-head", Remote, LeaseRef], _root, ct);
        if (code != 0) return (null, null, $"couldn't fetch the crew's lease from {Remote}: {FirstLine(output)}");
        (code, output) = await _git("git", ["log", "-1", "--format=%B", sha], _root, ct);
        if (code != 0) return (null, null, $"couldn't read the crew's lease: {FirstLine(output)}");
        try
        {
            // Anything that isn't a lease counts as a lapsed one; the sha still guards replacing it.
            var lease = JsonSerializer.Deserialize<CrewLease>(output.Trim(), BotStore.Json);
            return (sha, lease is { HolderId.Length: > 0 } ? lease : null, null);
        }
        catch (JsonException)
        {
            return (sha, null, null);
        }
    }

    private async Task<(bool Ok, bool Conflict, string? Problem, string? Sha)> PushLeaseAsync(CrewLease lease, string? expected, CancellationToken ct)
    {
        var commit = await CommitAsync(await EmptyTreeAsync(ct), JsonSerializer.Serialize(lease, BotStore.Json), ct);
        if (commit.Problem is not null) return (false, false, commit.Problem, null);
        var (ok, conflict, problem) = await PushAsync(commit.Sha!, LeaseRef, expected ?? "", ct);
        return (ok, conflict, problem, commit.Sha);
    }

    /// <summary>How many times a push that lost a race for the ref's lock is tried again before it counts as a problem.</summary>
    internal const int PushAttempts = 4;

    // The ref is updated only if it's still what was read ("" for: doesn't exist), which the remote checks atomically.
    // Git words a lost race differently by version and platform: a push that collided with another machine's lock
    // (Windows holds them longer) can fail without saying "already exists". So a failure that doesn't read as a
    // conflict is settled by the remote itself: the ref moved, so another machine got there first; it holds this
    // push, so this one landed; it's unchanged, so the other write was still in flight, and the push is tried again.
    private async Task<(bool Ok, bool Conflict, string? Problem)> PushAsync(string sha, string refName, string expected, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var (code, output) = await _git("git",
                ["push", "--quiet", "--no-verify", Remote, $"{sha}:{refName}", $"--force-with-lease={refName}:{expected}"], _root, ct);
            if (code == 0) return (true, false, null);
            if (output.Contains("stale info", StringComparison.OrdinalIgnoreCase)
                || output.Contains("[rejected]", StringComparison.OrdinalIgnoreCase)
                || output.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                return (false, true, null);

            var problem = $"couldn't write to {Remote}: {FirstLine(output)}";
            var (lsCode, lsOutput) = await _git("git", ["ls-remote", Remote, refName], _root, ct);
            if (lsCode != 0) return (false, false, problem);
            var now = lsOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Split('\t'))
                .FirstOrDefault(f => f.Length == 2 && f[1].Trim() == refName)?[0].Trim() ?? "";
            if (now == sha) return (true, false, null);
            if (now != expected) return (false, true, null);
            if (attempt >= PushAttempts) return (false, false, problem);
            await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
        }
    }

    private string? _emptyTree;

    private async Task<string> EmptyTreeAsync(CancellationToken ct)
    {
        if (_emptyTree is not null) return _emptyTree;
        var empty = Path.Combine(Path.GetTempPath(), $"fuseraft-empty-{Guid.NewGuid():N}");
        await File.WriteAllBytesAsync(empty, [], ct);
        try
        {
            var (code, output) = await _git("git", ["hash-object", "-t", "tree", "-w", empty], _root, ct);
            if (code != 0) throw new InvalidOperationException($"git couldn't write an empty tree: {FirstLine(output)}");
            return _emptyTree = output.Trim();
        }
        finally
        {
            File.Delete(empty);
        }
    }

    private async Task<(string? Sha, string? Problem)> CommitAsync(string tree, string message, CancellationToken ct)
    {
        var (code, output) = await _git("git",
            ["-c", "user.name=fuseraft crew", "-c", "user.email=crew@bots.fuseraft.invalid", "-c", "commit.gpgsign=false",
             "commit-tree", "--no-gpg-sign", tree, "-m", message], _root, ct);
        return code == 0 ? (output.Trim(), null) : (null, $"git couldn't write the lease: {FirstLine(output)}");
    }

    public async Task<string> LabelAsync(CancellationToken ct)
    {
        if (_label is not null) return _label;
        var (code, name) = await _git("git", ["config", "user.name"], _root, ct);
        var who = code == 0 && name.Trim().Length > 0 ? name.Trim() : Environment.UserName;
        return _label = $"{who} on {Environment.MachineName}";
    }

    private static string LoadHolderId()
    {
        var path = Path.Combine(FuseraftPaths.GlobalRoot, "bots", "holder.id");
        try
        {
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } id) return id;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var fresh = Guid.NewGuid().ToString("N")[..16];
            BotStore.WriteAtomic(path, fresh);
            return fresh;
        }
        catch (IOException)
        {
            return Guid.NewGuid().ToString("N")[..16];
        }
    }

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no output";

    /// <summary>Runs git for the lease: never asks for a password (it would hang a tick), and gives up after 30 seconds.</summary>
    public static readonly BotCommandRunner Git = async (program, args, cwd, ct) =>
    {
        var psi = new ProcessStartInfo(program)
        {
            WorkingDirectory       = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"]     = "never";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (124, "git took longer than 30 seconds");
            }
            var err = await stderr;
            var output = await stdout;
            return (p.ExitCode, p.ExitCode == 0 ? output : err.Trim().Length > 0 ? err.Trim() : output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (127, "git is not installed or not on PATH");
        }
    };
}
