using System.CommandLine;
using System.Net.Http.Json;
using System.Reflection;
using Spectre.Console;

namespace CoralBridge.Cli;

public class Program
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static readonly string CliVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    // Shared options
    private static readonly Option<string> UrlOption = new(
        ["--url", "-u"],
        () => "http://localhost:5555",
        "CoralBridge service URL");

    private static readonly Option<bool> FahrenheitOption = new(
        ["--fahrenheit", "-f"],
        () => false,
        "Display temperature in Fahrenheit instead of Celsius");

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);

        var watchOption = new Option<bool>(
            ["--watch", "-w"],
            () => false,
            "Continuously monitor stats (refresh every second)");

        var rootCommand = new RootCommand("CoralBridge CLI - Monitor the CoralBridge service");

        // stats command
        var statsCommand = new Command("stats", "Display inference statistics");
        statsCommand.AddOption(UrlOption);
        statsCommand.AddOption(watchOption);
        statsCommand.AddOption(FahrenheitOption);
        statsCommand.SetHandler(HandleStatsCommand, UrlOption, watchOption, FahrenheitOption);
        rootCommand.AddCommand(statsCommand);

        // health command
        var healthCommand = new Command("health", "Check service health");
        healthCommand.AddOption(UrlOption);
        healthCommand.SetHandler(HandleHealthCommand, UrlOption);
        rootCommand.AddCommand(healthCommand);

        // version command
        var versionCommand = new Command("version", "Show CLI and service versions");
        versionCommand.AddOption(UrlOption);
        versionCommand.SetHandler(HandleVersionCommand, UrlOption);
        rootCommand.AddCommand(versionCommand);

        return await rootCommand.InvokeAsync(args);
    }

    private static bool IsConnectionError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException
            or InvalidOperationException or UriFormatException or NotSupportedException or IOException;

    private static async Task HandleVersionCommand(string url)
    {
        AnsiConsole.MarkupLine($"[bold #ff806e]coralctl[/]  {CliVersion}");
        try
        {
            var info = await HttpClient.GetFromJsonAsync<ServiceInfoResponse>($"{url.TrimEnd('/')}/");
            AnsiConsole.WriteLine($"Service   {info?.Version ?? "Unknown"}");
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            AnsiConsole.WriteLine($"Service unavailable. {ex.Message}");
        }
    }

    private static async Task HandleHealthCommand(string url)
    {
        try
        {
            using var response = await HttpClient.GetAsync($"{url.TrimEnd('/')}/health");
            // A 503 still carries the detector's health report.
            if (response.StatusCode != System.Net.HttpStatusCode.ServiceUnavailable)
                response.EnsureSuccessStatusCode();
            var report = await response.Content.ReadFromJsonAsync<HealthResponse>()
                ?? throw new System.Text.Json.JsonException("Empty health report.");
            AnsiConsole.Write(Dashboard.Health(report, CliVersion, AnsiConsole.Profile.Width));
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            AnsiConsole.WriteLine($"Health unavailable. {ex.Message}");
        }
    }

    private static async Task<StatsResponse> FetchStats(string url, CancellationToken token) =>
        await HttpClient.GetFromJsonAsync<StatsResponse>($"{url.TrimEnd('/')}/stats", token)
            ?? throw new System.Text.Json.JsonException("Empty statistics report.");

    private static async Task HandleStatsCommand(string url, bool watch, bool fahrenheit)
    {
        if (!watch)
        {
            try
            {
                var stats = await FetchStats(url, CancellationToken.None);
                AnsiConsole.Write(Dashboard.Stats(stats, fahrenheit, AnsiConsole.Profile.Width));
            }
            catch (Exception ex) when (IsConnectionError(ex))
            {
                AnsiConsole.WriteLine($"Stats unavailable. {ex.Message}");
            }
            return;
        }

        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            stop.Cancel();
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            await AnsiConsole.Live(new Text("Connecting…")).StartAsync(async ctx =>
            {
                var samples = new List<double>(60);
                StatsResponse? stats = null;
                var paused = false;
                while (!stop.IsCancellationRequested)
                {
                    if (!Console.IsInputRedirected && Console.KeyAvailable &&
                        Console.ReadKey(true).Key == ConsoleKey.Spacebar && stats != null)
                        paused = !paused;

                    if (!paused)
                    {
                        try
                        {
                            var next = await FetchStats(url, stop.Token);
                            if (next.UptimeSeconds < stats?.UptimeSeconds)
                                samples.Clear();
                            stats = next;
                            if (samples.Count == 60) samples.RemoveAt(0);
                            samples.Add(next.InferencesPerSecond);
                        }
                        catch (Exception ex) when (!stop.IsCancellationRequested && IsConnectionError(ex))
                        {
                            stats = null;
                            samples.Clear();
                            ctx.UpdateTarget(new Text($"Stats unavailable. {ex.Message}\nRetrying…  Ctrl+C exit"));
                        }
                    }
                    if (stats != null)
                        ctx.UpdateTarget(Dashboard.Stats(stats, fahrenheit, AnsiConsole.Profile.Width, samples, paused));
                    await Task.Delay(1000, stop.Token);
                }
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }
}
