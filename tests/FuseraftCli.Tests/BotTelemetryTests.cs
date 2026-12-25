using System.Diagnostics.Metrics;
using fuseraft.Cli.Telemetry;
using fuseraft.Core.Bots;

namespace FuseraftCli.Tests;

public sealed class BotTelemetryTests
{
    [Theory]
    [InlineData("schedule '0 9 * * 1-5'", "schedule")]
    [InlineData("a failed CI run on main on GitLab", "ciFailed")]
    [InlineData("a new issue labelled 'bug'", "issueOpened")]
    [InlineData("new items from a command", "poll")]
    [InlineData("a message from another bot", "mail")]
    [InlineData("work queued at its station", "work")]
    [InlineData("asked by maya", "other")]
    public void A_trigger_is_counted_by_its_kind_never_its_detail(string trigger, string kind) =>
        Assert.Equal(kind, BotTelemetry.Trigger(trigger));

    [Fact]
    public void A_finished_wake_is_counted_with_its_outcome_duration_and_tokens()
    {
        var seen = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) => { if (i.Meter.Name == BotTelemetry.MeterName) l.EnableMeasurementEvents(i); };
        listener.SetMeasurementEventCallback<long>((i, v, tags, _) =>
            Record(i, v, tags));
        listener.SetMeasurementEventCallback<double>((i, v, tags, _) =>
            Record(i, v, tags));
        listener.Start();
        var bot   = $"tidy-{Guid.NewGuid():N}";
        var start = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

        BotTelemetry.Record(bot, new BotRun { Trigger = "work queued at its station", Outcome = BotOutcomes.Failed, StartedAt = start,
                                              EndedAt = start.AddSeconds(90), InputTokens = 1_000, OutputTokens = 200 }, telemetry: null);

        var mine = seen.Where(m => Equals(m.Tags.GetValueOrDefault("bot.name"), bot)).ToList();
        var wake = Assert.Single(mine, m => m.Name == "fuseraft.bot.wakes");
        Assert.Equal((1d, "work", BotOutcomes.Failed), (wake.Value, wake.Tags["bot.trigger"], wake.Tags["outcome"]));
        Assert.Equal(90d, Assert.Single(mine, m => m.Name == "fuseraft.bot.wake.duration_seconds").Value);
        Assert.Equal(1_200d, mine.Where(m => m.Name == "fuseraft.bot.tokens").Sum(m => m.Value));

        void Record(Instrument i, double v, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var d = new Dictionary<string, object?>();
            foreach (var t in tags) d[t.Key] = t.Value;
            lock (seen) seen.Add((i.Name, v, d));
        }
    }
}
