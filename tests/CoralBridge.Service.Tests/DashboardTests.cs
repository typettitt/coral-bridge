using CoralBridge.Cli;
using Spectre.Console;
using Spectre.Console.Rendering;
using Xunit;

namespace CoralBridge.Service.Tests;

public class DashboardTests
{
    private static string Render(IRenderable view, int width)
    {
        using var output = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(output)
        });
        console.Profile.Width = width;
        console.Write(view);
        return output.ToString();
    }

    [Theory]
    [InlineData(42)]
    [InlineData(80)]
    public void IdleMonitorSupportsMissingDeviceAndPause(int width)
    {
        var text = Render(Dashboard.Stats(new(), false, width, [0, 0], true), width);
        Assert.Contains("Device unknown", text);
        Assert.Contains("No samples", text);
        Assert.Contains("PAUSED", text);
        Assert.Contains("resume", text);
        Assert.All(text.Split('\n'), line => Assert.True(line.TrimEnd().Length <= width));
    }

    [Fact]
    public void ReportsFailuresAndEscapesModelName()
    {
        var stats = new StatsResponse
        {
            TotalInferences = 1,
            FailedInferences = 1,
            Device = new() { TemperatureCelsius = 0, Model = "[red]test[/]" }
        };
        var text = Render(Dashboard.Stats(stats, true, 80), 80);
        Assert.Contains("[red]test[/]", text);
        Assert.Contains("1 failed", text);
        Assert.Contains("32", text);
        Assert.Contains("°F", text);
        Assert.Contains("Edge TPU inactive", text);
    }
}
