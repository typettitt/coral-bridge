using Spectre.Console;
using Spectre.Console.Rendering;

namespace CoralBridge.Cli;

internal static class Dashboard
{
    private const string Coral = "#ff806e";
    private const string Mint = "#50cfaa";
    private const string Sky = "#70b8ff";
    private const string Amber = "#efad48";

    // All service text is untrusted, including model names and runtime build labels.
    private static string Literal(string? value) => Markup.Escape(string.IsNullOrWhiteSpace(value)
        ? "Unknown" : string.Concat(value.Where(c => !char.IsControl(c))));

    private static string Line(string label, string value) => $"{label,-13} {value}";

    private static Panel Frame(string title, IEnumerable<string> lines, int width)
    {
        return new Panel(new Markup(string.Join("\n", lines))) { Width = Math.Min(width, 82), Expand = true }
            .Header($" [bold {Coral}]CoralBridge[/]  /  {title} ")
            .Border(BoxBorder.Rounded)
            .BorderColor(new Color(111, 132, 155))
            .Padding(2, 1);
    }

    public static IRenderable Health(HealthResponse health, string version, int width)
    {
        var color = health.Status == "healthy" ? Mint : Amber;
        return Frame("Service health", [
            Line("Status", $"[bold {color}]{Literal(health.Status)}[/]"),
            Line("Edge TPU", health.UsingEdgeTpu ? $"[{Mint}]Active[/]" : $"[{Amber}]Inactive[/]"),
            Line("Model", Literal(health.Model)),
            Line("Input", $"{health.InputWidth} × {health.InputHeight} px"),
            Line("Versions", $"Service {Literal(health.Version)}  /  CLI {Literal(version)}")
        ], width);
    }

    public static IRenderable Stats(StatsResponse stats, bool fahrenheit, int width,
        IReadOnlyList<double>? samples = null, bool paused = false)
    {
        var device = stats.Device;
        var active = device?.UsingEdgeTpu == true && device.Status == "ready";
        var status = device == null ? "Device unknown" :
            $"{Literal(device.Status)}  /  Edge TPU {(device.UsingEdgeTpu ? "active" : "inactive")}";
        var uptime = TimeSpan.FromSeconds(stats.UptimeSeconds);
        var rate = $"{stats.InferencesPerSecond:F1} inf/s";
        var latency = stats.TotalInferences > 0 ? stats.LatencyMs : null;
        var avg = latency == null ? "No samples" : $"{latency.Average:F1} ms";
        var temp = device?.TemperatureCelsius is double c
            ? fahrenheit ? $"{c * 1.8 + 32:F1} °F" : $"{c:F1} °C"
            : "Unavailable";
        var wide = width >= 68;
        var lines = new List<string>
        {
            $"[bold {(active ? Mint : Amber)}]{status}[/]",
            ""
        };
        if (wide)
        {
            lines.Add($"[bold]{"THROUGHPUT",-21}{"AVG LATENCY",-21}TEMPERATURE[/]");
            lines.Add($"[bold {Coral}]{rate,-21}[/][bold {Sky}]{avg,-21}[/][bold]{temp}[/]");
        }
        else
        {
            lines.Add(Line("Throughput", rate));
            lines.Add(Line("Avg latency", avg));
            lines.Add(Line("Temperature", temp));
        }

        if (samples is { Count: > 0 })
        {
            var size = Math.Clamp(width - 22, 1, 60);
            var values = samples.TakeLast(size).ToArray();
            var peak = values.Max();
            const string bars = "▁▂▃▄▅▆▇█";
            var chart = string.Concat(values.Select(x => x <= 0 ? '·' :
                bars[(int)Math.Round(x / peak * 7)]));
            lines.Add("");
            lines.Add(Line("Rate history", $"[{Coral}]{chart.PadLeft(size, '·')}[/]"));
            lines.Add(Line("Peak", $"{peak:F1} inf/s over {values.Length} sample{(values.Length == 1 ? "" : "s")}"));
        }

        lines.Add("");
        var failed = stats.FailedInferences;
        var success = stats.TotalInferences == 0 ? "No samples" : $"{stats.SuccessRate * 100:F2}%";
        lines.Add(Line("Inferences", $"[bold]{stats.TotalInferences:N0}[/] total"));
        lines.Add(Line("Success", $"{success}  /  {stats.SuccessfulInferences:N0} passed  /  [{(failed == 0 ? Mint : Amber)}]{failed:N0} failed[/]"));
        if (latency != null)
            lines.Add(Line("Latency", $"[{Sky}]{latency.P95:F1} ms p95[/]  /  {latency.Min:F1}–{latency.Max:F1} ms range"));
        lines.Add("");
        lines.Add(Line("Uptime", $"{(int)uptime.TotalDays}d {uptime:hh\\:mm\\:ss}"));
        lines.Add(Line("Device", Literal(device?.Type)));
        lines.Add(Line("Model", Literal(device?.Model)));
        if (!string.IsNullOrWhiteSpace(device?.RuntimeVersion))
            lines.Add(Line("Runtime", Literal(device.RuntimeVersion)));

        var title = samples == null ? "Snapshot" : paused ? "PAUSED" : "Live monitor";
        var panel = Frame(title, lines, width);
        return samples == null ? panel : new Rows(panel, new Markup(
            $"  [bold]Space[/] {(paused ? "resume" : "pause")}    [bold]Ctrl+C[/] exit"));
    }
}
