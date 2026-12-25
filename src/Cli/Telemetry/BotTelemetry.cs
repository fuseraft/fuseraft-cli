using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using fuseraft.Core.Bots;
using fuseraft.Core.Models;

namespace fuseraft.Cli.Telemetry;

/// <summary>
/// Metrics for bot wakes: how many ended and how (failed, refused, over budget), how long they took and what they
/// spent. Exported to the global <c>telemetry.otlpEndpoint</c> when one is set, so a crew's failures show on the
/// same dashboard as its team runs.
/// </summary>
public static class BotTelemetry
{
    public const string MeterName = "fuseraft.bots";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Wakes =
        Meter.CreateCounter<long>("fuseraft.bot.wakes", description: "Bot wakes that ended, by bot, trigger and outcome.");
    private static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>("fuseraft.bot.wake.duration_seconds", unit: "s", description: "Wall-clock seconds per bot wake.");
    private static readonly Counter<long> Tokens =
        Meter.CreateCounter<long>("fuseraft.bot.tokens", description: "Tokens bot wakes spent, by bot and direction.");

    /// <summary>Records a finished wake, and sends it when <paramref name="telemetry"/> names an endpoint.</summary>
    public static void Record(string bot, BotRun run, TelemetryConfig? telemetry)
    {
        using var provider = telemetry is null ? null : Exporter(telemetry);
        var tags = new TagList { { "bot.name", bot }, { "bot.trigger", Trigger(run.Trigger) }, { "outcome", run.Outcome } };
        Wakes.Add(1, tags);
        if (run.EndedAt is { } ended) Duration.Record((ended - run.StartedAt).TotalSeconds, tags);
        if (run.InputTokens > 0)  Tokens.Add(run.InputTokens,  new TagList { { "bot.name", bot }, { "direction", "input" } });
        if (run.OutputTokens > 0) Tokens.Add(run.OutputTokens, new TagList { { "bot.name", bot }, { "direction", "output" } });
        provider?.ForceFlush(5_000);
    }

    private static readonly (string Prefix, string Kind)[] Kinds =
    [
        ("schedule", "schedule"), ("a failed CI run", BotEvents.CiFailed), ("a new issue", BotEvents.IssueOpened),
        ("new items", BotEvents.Poll), ("a message", BotEvents.Mail), ("work queued", BotEvents.Work),
    ];

    /// <summary>
    /// The trigger's kind (<c>schedule</c>, <c>work</c>, …) from <see cref="BotTrigger.Describe"/>'s sentence, never
    /// its detail, so a metric doesn't get a series per schedule or label. Anything else (a wake someone asked for) is <c>other</c>.
    /// </summary>
    internal static string Trigger(string trigger) =>
        Kinds.FirstOrDefault(k => trigger.StartsWith(k.Prefix, StringComparison.Ordinal)).Kind ?? "other";

    private static MeterProvider? Exporter(TelemetryConfig cfg)
    {
        try
        {
            return Sdk.CreateMeterProviderBuilder()
                .SetResourceBuilder(ResourceBuilder.CreateDefault().AddService(cfg.ServiceName ?? "fuseraft-bots"))
                .AddMeter(MeterName)
                .AddOtlpExporter(o => o.Endpoint = new Uri(cfg.OtlpEndpoint))
                .Build();
        }
        catch (UriFormatException) { return null; }
    }
}
