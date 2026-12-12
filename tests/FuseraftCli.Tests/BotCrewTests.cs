using fuseraft.Cli.Bots;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

/// <summary>The crew lease against a real bare repository as origin, with two clones as two machines.</summary>
[Collection("FuseraftHomeEnv")]
public sealed class BotCrewTests : IDisposable
{
    private readonly BotTestHome _home = new();
    private readonly string _origin;
    private readonly string _laptop;
    private readonly string _desktop;
    private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    public BotCrewTests()
    {
        var root = Path.GetDirectoryName(_home.Project)!;
        _origin  = Path.Combine(root, "origin.git");
        _laptop  = _home.Project;
        _desktop = Path.Combine(root, "desktop");
        Git(root, "init", "--quiet", "--bare", _origin);
        foreach (var clone in new[] { _laptop, _desktop })
        {
            Directory.CreateDirectory(clone);
            Git(clone, "init", "--quiet");
            Git(clone, "remote", "add", "origin", _origin);
        }
    }

    public void Dispose() => _home.Dispose();

    private static void Git(string cwd, params string[] args)
    {
        var (code, output) = BotCrew.Git("git", args, cwd, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(code == 0, $"git {string.Join(' ', args)}: {output}");
    }

    private BotCrew Crew(string clone, string id, BotCommandRunner? git = null) =>
        new(clone, git, () => _now, holderId: id, holderLabel: $"{id} on test");

    private BotDefinition Medic() => _home.Bot("medic", "triggers:\n  - event: ciFailed");

    [Fact]
    public async Task Without_a_remote_the_crew_runs_locally()
    {
        var lone = Path.Combine(Path.GetDirectoryName(_home.Project)!, "lone");
        Directory.CreateDirectory(lone);
        Git(lone, "init", "--quiet");

        var status = await Crew(lone, "a").EnsureAsync([Medic()], CancellationToken.None);

        Assert.Equal(CrewStanding.Local, status.Standing);
    }

    [Fact]
    public async Task The_first_machine_takes_the_crew_and_the_second_stands_by()
    {
        var bots = new[] { Medic() };

        Assert.Equal(CrewStanding.Mine, (await Crew(_laptop, "laptop").EnsureAsync(bots, CancellationToken.None)).Standing);
        var desktop = await Crew(_desktop, "desktop").EnsureAsync(bots, CancellationToken.None);

        Assert.Equal(CrewStanding.Theirs, desktop.Standing);
        Assert.Equal("laptop on test", desktop.Holder);
    }

    [Fact]
    public async Task A_lapsed_lease_is_taken_over_and_the_triggers_carry_on_from_it()
    {
        var bot = Medic();
        new BotStore(_laptop, "medic").UpdateState(s =>
        {
            s.Triggers["event:ciFailed::"] = new BotTriggerState { Cursor = "500", LastFiredAt = _now };
            s.Paused = true;
        });
        await Crew(_laptop, "laptop").EnsureAsync([bot], CancellationToken.None);

        _now += BotCrew.Ttl + TimeSpan.FromMinutes(1);
        var desktop = await Crew(_desktop, "desktop").EnsureAsync([bot], CancellationToken.None);

        Assert.Equal(CrewStanding.Mine, desktop.Standing);
        Assert.Equal("laptop on test", desktop.TookOverFrom);
        var state = new BotStore(_desktop, "medic").LoadState();
        Assert.Equal("500", state.Triggers["event:ciFailed::"].Cursor);
        Assert.True(state.Paused);
    }

    [Fact]
    public async Task Take_moves_a_live_crew_and_the_old_machine_sees_it_at_its_next_check()
    {
        var bots   = new[] { Medic() };
        var laptop = Crew(_laptop, "laptop");
        await laptop.EnsureAsync(bots, CancellationToken.None);

        Assert.Equal(CrewStanding.Mine, (await Crew(_desktop, "desktop").EnsureAsync(bots, CancellationToken.None, take: true)).Standing);

        var again = await laptop.EnsureAsync(bots, CancellationToken.None);
        Assert.Equal(CrewStanding.Theirs, again.Standing);
        Assert.Equal("desktop on test", again.Holder);
    }

    [Fact]
    public async Task Between_renewals_an_unchanged_lease_is_not_read_or_written()
    {
        var bots  = new[] { Medic() };
        var calls = 0;
        BotCommandRunner counting = (p, a, c, ct) => { if (a[0] is "fetch" or "push") Interlocked.Increment(ref calls); return BotCrew.Git(p, a, c, ct); };
        var laptop = Crew(_laptop, "laptop", counting);

        await laptop.EnsureAsync(bots, CancellationToken.None);
        var before = calls;
        _now += TimeSpan.FromMinutes(5);
        Assert.Equal(CrewStanding.Mine, (await laptop.EnsureAsync(bots, CancellationToken.None)).Standing);
        Assert.Equal(before, calls);

        _now += BotCrew.RenewEvery;
        await laptop.EnsureAsync(bots, CancellationToken.None);
        Assert.True(calls > before);
    }

    [Fact]
    public async Task An_event_is_claimed_once_across_machines()
    {
        var id = BotCrew.ClaimId("medic", "event:ciFailed::", "46172735709");

        var first  = await Crew(_laptop, "laptop").ClaimAsync([id], CancellationToken.None);
        var second = await Crew(_desktop, "desktop").ClaimAsync([id], CancellationToken.None);

        Assert.Contains(id, first.Won);
        Assert.Contains(id, second.Taken);
        Assert.Empty(second.Problems);
    }

    [Fact]
    public async Task Racing_claims_have_one_winner()
    {
        var id     = BotCrew.ClaimId("medic", "cron:0 9 * * *", "202612070900");
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            Crew(i % 2 == 0 ? _laptop : _desktop, $"m{i}").ClaimAsync([id], CancellationToken.None)));

        Assert.Empty(claims.SelectMany(c => c.Problems));
        Assert.Equal(1, claims.Count(c => c.Won.Contains(id)));
        Assert.Equal(3, claims.Count(c => c.Taken.Contains(id)));
    }

    // How git on Windows can word a push that lost the race for the ref's lock: no "already exists", no "[rejected]".
    private const string LockLoss = " ! [remote rejected] 0123abc -> refs/fuseraft/claims/x (failed to lock)\nerror: failed to push some refs";

    private static bool IsPush(IReadOnlyList<string> args) => args.Count > 0 && args[0] == "push";

    [Fact]
    public async Task A_claim_that_lost_a_lock_race_is_taken_when_another_machine_holds_the_ref()
    {
        var id = BotCrew.ClaimId("medic", "cron:0 9 * * *", "202612070900");
        Assert.Contains(id, (await Crew(_laptop, "first").ClaimAsync([id], CancellationToken.None)).Won);
        BotCommandRunner lockWorded = async (p, a, c, ct) =>
        {
            var r = await BotCrew.Git(p, a, c, ct);
            return IsPush(a) && r.ExitCode != 0 ? (r.ExitCode, LockLoss) : r;
        };

        var claims = await Crew(_desktop, "second", lockWorded).ClaimAsync([id], CancellationToken.None);

        Assert.Contains(id, claims.Taken);
        Assert.Empty(claims.Problems);
    }

    [Fact]
    public async Task A_claim_whose_push_hit_a_lock_still_in_use_is_tried_again_and_wins()
    {
        var id = BotCrew.ClaimId("medic", "cron:0 9 * * *", "202612070900");
        var pushes = 0;
        BotCommandRunner lockedOnce = (p, a, c, ct) =>
            IsPush(a) && Interlocked.Increment(ref pushes) == 1 ? Task.FromResult((1, LockLoss)) : BotCrew.Git(p, a, c, ct);

        var claims = await Crew(_laptop, "only", lockedOnce).ClaimAsync([id], CancellationToken.None);

        Assert.Contains(id, claims.Won);
        Assert.Equal(2, pushes);
    }

    [Fact]
    public async Task A_claim_that_landed_but_reported_a_failure_is_won()
    {
        var id = BotCrew.ClaimId("medic", "cron:0 9 * * *", "202612070900");
        BotCommandRunner landedThenFailed = async (p, a, c, ct) =>
        {
            var r = await BotCrew.Git(p, a, c, ct);
            return IsPush(a) ? (1, LockLoss) : r;
        };

        var claims = await Crew(_laptop, "only", landedThenFailed).ClaimAsync([id], CancellationToken.None);

        Assert.Contains(id, claims.Won);
    }

    [Fact]
    public async Task A_push_that_keeps_failing_without_the_ref_moving_is_a_problem_after_a_few_tries()
    {
        var id = BotCrew.ClaimId("medic", "cron:0 9 * * *", "202612070900");
        var pushes = 0;
        BotCommandRunner refused = (p, a, c, ct) =>
        {
            if (!IsPush(a)) return BotCrew.Git(p, a, c, ct);
            Interlocked.Increment(ref pushes);
            return Task.FromResult((1, "remote: permission denied"));
        };

        var claims = await Crew(_laptop, "only", refused).ClaimAsync([id], CancellationToken.None);

        Assert.Empty(claims.Won);
        Assert.Empty(claims.Taken);
        Assert.Contains("permission denied", Assert.Single(claims.Problems));
        Assert.Equal(BotCrew.PushAttempts, pushes);
    }

    [Fact]
    public async Task A_released_crew_is_taken_by_the_next_machine_with_its_triggers()
    {
        var bot    = Medic();
        var laptop = Crew(_laptop, "laptop");
        new BotStore(_laptop, "medic").UpdateState(s => s.Triggers["event:ciFailed::"] = new BotTriggerState { Cursor = "42", LastFiredAt = _now });
        await laptop.EnsureAsync([bot], CancellationToken.None);

        Assert.Equal(CrewStanding.Local, (await laptop.ReleaseAsync([bot], CancellationToken.None)).Standing);
        var desktop = await Crew(_desktop, "desktop").EnsureAsync([bot], CancellationToken.None);

        Assert.Equal(CrewStanding.Mine, desktop.Standing);
        Assert.Contains("released", desktop.TookOverFrom);
        Assert.Equal("42", new BotStore(_desktop, "medic").LoadState().Triggers["event:ciFailed::"].Cursor);
    }

    [Fact]
    public async Task An_unreachable_remote_wakes_nothing()
    {
        Git(_laptop, "remote", "set-url", "origin", Path.Combine(Path.GetDirectoryName(_home.Project)!, "missing.git"));

        var status = await Crew(_laptop, "laptop").EnsureAsync([Medic()], CancellationToken.None);

        Assert.Equal(CrewStanding.Unavailable, status.Standing);
        Assert.Contains("couldn't reach origin", status.Problem);
    }

    [Fact]
    public async Task With_the_lease_off_the_crew_runs_locally_even_with_a_remote()
    {
        var crew = Crew(_laptop, "laptop");
        crew.SetLeaseOff(true);

        var status = await crew.EnsureAsync([Medic()], CancellationToken.None);

        Assert.Equal(CrewStanding.Local, status.Standing);
        Assert.True(status.LeaseOff);
    }

    [Fact]
    public void A_claim_is_behind_once_the_triggers_have_moved_past_it()
    {
        var state = new BotState();
        state.Triggers["event:ciFailed::"] = new BotTriggerState { Cursor = "100" };
        state.Triggers["cron:0 9 * * *"]  = new BotTriggerState { LastFiredAt = new DateTimeOffset(2026, 12, 7, 9, 0, 30, TimeSpan.Zero) };
        string Hash(string key) => BotCrew.ClaimId("b", key, "x").Split('/')[1];

        Assert.True(BotCrew.IsBehind(state, Hash("event:ciFailed::"), "100"));
        Assert.False(BotCrew.IsBehind(state, Hash("event:ciFailed::"), "101"));
        Assert.True(BotCrew.IsBehind(state, Hash("cron:0 9 * * *"), "202612070900"));
        Assert.False(BotCrew.IsBehind(state, Hash("cron:0 9 * * *"), "202612080900"));
        Assert.False(BotCrew.IsBehind(state, "0000000000", "1"));
    }

    [Fact]
    public void Claim_ids_are_safe_ref_names()
    {
        var id = BotCrew.ClaimId("medic", "cron:0 9 * * 1-5", "2026:12 07");

        Assert.Matches("^medic/[0-9a-f]{10}/20261207$", id);
    }

    [Fact]
    public async Task A_cached_status_goes_to_the_remote_once_a_minute_while_nobody_runs_the_crew()
    {
        var calls = 0;
        BotCommandRunner counting = (p, a, c, ct) => { if (a[0] == "ls-remote") Interlocked.Increment(ref calls); return BotCrew.Git(p, a, c, ct); };
        var laptop = Crew(_laptop, "laptop", counting);

        Assert.Equal(CrewStanding.Local, (await laptop.StandingAsync(CancellationToken.None)).Standing);
        var first = calls;
        _now += TimeSpan.FromSeconds(30);
        await laptop.StandingAsync(CancellationToken.None);
        Assert.Equal(first, calls);

        _now += TimeSpan.FromSeconds(31);
        await laptop.StandingAsync(CancellationToken.None);
        Assert.True(calls > first);
        await laptop.StandingAsync(CancellationToken.None, refresh: true);
        Assert.True(calls > first + 1);
    }

    [Fact]
    public async Task A_machine_standing_by_notices_a_release_at_its_next_tick()
    {
        var bots    = new[] { Medic() };
        var laptop  = Crew(_laptop, "laptop");
        var desktop = Crew(_desktop, "desktop");
        Assert.True((await laptop.EnsureAsync(bots, CancellationToken.None)).Acquired);
        Assert.Equal(CrewStanding.Theirs, (await desktop.EnsureAsync(bots, CancellationToken.None)).Standing);

        await laptop.ReleaseAsync(bots, CancellationToken.None);
        _now += TimeSpan.FromMinutes(1);
        var next = await desktop.EnsureAsync(bots, CancellationToken.None);

        Assert.Equal(CrewStanding.Mine, next.Standing);
        Assert.True(next.Acquired);
        Assert.False((await desktop.EnsureAsync(bots, CancellationToken.None, refresh: true)).Acquired);
    }
}
