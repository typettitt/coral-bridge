using System.Text.Json;
using CoralBridge.Core;
using Xunit;

namespace CoralBridge.Service.Tests;

public class DetectionMetricsTests
{
    [Fact]
    public void KeepsBoundedSamplesAndCumulativeCount()
    {
        var metrics = new DetectionMetrics();
        for (var i = 0; i < DetectionMetrics.SampleCapacity * 3; i++)
            metrics.Record("invoke", i + 0.125);
        var timing = metrics.Snapshot().TimingMs["invoke"];
        Assert.Equal(DetectionMetrics.SampleCapacity * 3, timing.Count);
        Assert.Equal(DetectionMetrics.SampleCapacity, timing.SampleCount);
        Assert.Equal(DetectionMetrics.SampleCapacity * 2 + 0.125, timing.Min);
        Assert.Equal(DetectionMetrics.SampleCapacity * 3 - 1 + 0.125, timing.Max);
        Assert.True(timing.P50 <= timing.P95 && timing.P95 <= timing.P99);
    }

    [Fact]
    public void RejectsInvalidDurationsAndUnboundedMetricNames()
    {
        var metrics = new DetectionMetrics();
        foreach (var value in new[] { -1d, double.NaN, double.PositiveInfinity })
            metrics.Record("invoke", value);
        for (var i = 0; i < 10000; i++)
        {
            metrics.Record($"unexpected-{i}", 1);
            metrics.RecordFailure($"unexpected-{i}");
        }
        var snapshot = metrics.Snapshot();
        Assert.Equal(5, snapshot.TimingMs.Count);
        Assert.Equal(8, snapshot.Failures.Count);
        Assert.Equal(0, snapshot.TimingMs["invoke"].Count);
        Assert.Equal(10000, snapshot.Failures["other"]);
        Assert.DoesNotContain("NaN", JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public void RecordingIsThreadSafeAndSnapshotsDetached()
    {
        var metrics = new DetectionMetrics();
        var old = metrics.Snapshot();
        Parallel.For(0, 10000, _ =>
        {
            metrics.Record("request_total", 0.125);
            metrics.RecordFailure("timeout");
        });
        Assert.Equal(0, old.Failures["timeout"]);
        Assert.Equal(10000, metrics.Snapshot().Failures["timeout"]);
        Assert.Equal(10000, metrics.Snapshot().TimingMs["request_total"].Count);
    }

    [Fact]
    public void AdditivePipelinePreservesLegacyStatsFieldsAndUnits()
    {
        var metrics = new DetectionMetrics();
        metrics.Record("invoke", 20.125);
        var snapshot = new StatsSnapshot { TotalInferences = 12, LatencyMs = new LatencyStats { Average = 20 }, Pipeline = metrics.Snapshot() };
        var legacy = JsonSerializer.Deserialize<CoralBridge.Cli.StatsResponse>(JsonSerializer.Serialize(snapshot))!;
        Assert.Equal(12, legacy.TotalInferences);
        Assert.Equal(20, legacy.LatencyMs!.Average);
    }
}
