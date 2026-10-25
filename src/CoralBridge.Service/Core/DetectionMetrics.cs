using System.Text.Json.Serialization;

namespace CoralBridge.Core;

/// <summary>Fixed-cardinality, bounded timing samples. All durations are monotonic milliseconds.</summary>
public sealed class DetectionMetrics
{
    public const int SampleCapacity = 2048;
    private static readonly string[] Phases = ["admission", "preprocess", "invoke", "parse", "request_total"];
    private static readonly string[] Categories = ["invalid_request", "overload", "cancelled", "timeout", "not_ready", "inference", "internal", "other"];
    private readonly object _sync = new();
    private readonly Dictionary<string, Samples> _samples = Phases.ToDictionary(p => p, _ => new Samples());
    private readonly Dictionary<string, long> _failures = Categories.ToDictionary(p => p, _ => 0L);

    public void Record(string phase, double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds < 0)
            return;
        lock (_sync)
        {
            if (!_samples.TryGetValue(phase, out var samples))
                return;
            samples.Values[samples.Next] = milliseconds;
            samples.Next = (samples.Next + 1) % SampleCapacity;
            samples.Count++;
        }
    }

    public void RecordFailure(string category)
    {
        lock (_sync)
        {
            var key = _failures.ContainsKey(category) ? category : "other";
            _failures[key]++;
        }
    }

    public DetectionMetricsSnapshot Snapshot()
    {
        lock (_sync)
        {
            return new DetectionMetricsSnapshot(
                _samples.ToDictionary(pair => pair.Key, pair => Summarize(pair.Value)),
                new Dictionary<string, long>(_failures));
        }
    }

    private static TimingSummary Summarize(Samples samples)
    {
        var size = (int)Math.Min(samples.Count, SampleCapacity);
        if (size == 0)
            return new TimingSummary(0, 0, 0, 0, 0, 0, 0, 0);
        var values = samples.Values.AsSpan(0, size).ToArray();
        Array.Sort(values);
        var average = 0d;
        for (var i = 0; i < size; i++)
            average += (values[i] - average) / (i + 1);
        double Percentile(double fraction) => values[Math.Max(0, (int)Math.Ceiling(size * fraction) - 1)];
        return new TimingSummary(samples.Count, size, average, values[0], values[^1],
            Percentile(0.5), Percentile(0.95), Percentile(0.99));
    }

    private sealed class Samples
    {
        public double[] Values { get; } = new double[SampleCapacity];
        public long Count;
        public int Next;
    }
}

public sealed record DetectionMetricsSnapshot(
    [property: JsonPropertyName("timing_ms")] IReadOnlyDictionary<string, TimingSummary> TimingMs,
    [property: JsonPropertyName("failures")] IReadOnlyDictionary<string, long> Failures);

public sealed record TimingSummary(
    [property: JsonPropertyName("count")] long Count,
    [property: JsonPropertyName("sample_count")] int SampleCount,
    [property: JsonPropertyName("average")] double Average,
    [property: JsonPropertyName("min")] double Min,
    [property: JsonPropertyName("max")] double Max,
    [property: JsonPropertyName("p50")] double P50,
    [property: JsonPropertyName("p95")] double P95,
    [property: JsonPropertyName("p99")] double P99);
