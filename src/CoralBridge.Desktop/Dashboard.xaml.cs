using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CoralBridge.Cli;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CoralBridge.Desktop;

public partial class Dashboard : Window
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "CoralBridge.Desktop";
    private static readonly string Command = $"\"{Environment.ProcessPath}\" --tray";
    private readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:5555/"),
        Timeout = TimeSpan.FromSeconds(3)
    };
    private readonly List<double> rates = [];
    private readonly bool demo;
    private readonly CancellationTokenSource stop = new();
    private Forms.NotifyIcon? tray;
    private int tick;
    private bool exiting;

    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        if (args is ["--preview", var path])
        {
            new Dashboard(true).Export(path);
            return 0;
        }

        if (args is ["--check"])
        {
            var monitor = new Dashboard(false);
            app.Startup += async (_, _) =>
            {
                try
                {
                    app.Shutdown(await monitor.RefreshAsync(CancellationToken.None) ? 0 : 1);
                }
                catch (Exception ex) when (IsTelemetryError(ex))
                {
                    app.Shutdown(2);
                }
            };
            return app.Run();
        }

        bool demo = args.Contains("--demo");
        using var mutex = new Mutex(true, demo ? @"Local\CoralBridgeDemo" : @"Local\CoralBridgeDesktop", out bool first);
        if (!first)
        {
            MessageBox.Show("Open CoralBridge from the notification area.", "CoralBridge");
            return 0;
        }

        var window = new Dashboard(demo);
        app.MainWindow = window;
        using var icon = new System.Drawing.Icon(Application.GetResourceStream(new Uri("coral.ico", UriKind.Relative)).Stream, 32, 32);
        using var menu = new Forms.ContextMenuStrip();
        using var tray = new Forms.NotifyIcon { Icon = icon, ContextMenuStrip = menu, Text = "CoralBridge", Visible = true };
        window.tray = tray;
        menu.Items.Add("Open CoralBridge", null, (_, _) => window.Restore());
        menu.Items.Add("Exit monitor", null, (_, _) =>
        {
            window.exiting = true;
            window.Close();
        });
        tray.DoubleClick += (_, _) => window.Restore();
        app.SessionEnding += (_, _) => window.exiting = true;
        window.Closing += (_, e) =>
        {
            if (!window.exiting)
            {
                e.Cancel = true;
                window.Hide();
            }
        };
        window.Closed += (_, _) =>
        {
            window.stop.Cancel();
            window.client.Dispose();
        };
        if (!args.Contains("--tray")) window.Show();
        app.Startup += (_, _) => _ = window.PollAsync();
        return app.Run();
    }

    private Dashboard(bool simulated)
    {
        InitializeComponent();
        demo = simulated;
        if (demo)
        {
            Title = "CoralBridge • Demo";
            Endpoint.Text = "Demo  /  Simulated telemetry";
            Startup.Visibility = Visibility.Collapsed;
            for (int i = 0; i < 59; i++) rates.Add(NextRate());
        }
        else
        {
            Startup.IsEnabled = string.Equals(Path.GetFileName(Environment.ProcessPath), "CoralBridge.Desktop.exe",
                StringComparison.OrdinalIgnoreCase);
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                Startup.IsChecked = key?.GetValue(StartupName) as string == Command;
            }
            catch (Exception ex) when (IsRegistryError(ex))
            {
                Startup.IsEnabled = false;
                Startup.ToolTip = ex.Message;
            }
        }
    }

    private void Restore()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private static bool IsRegistryError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private void SetStartup(object sender, RoutedEventArgs e)
    {
        if (demo || !Startup.IsEnabled) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (Startup.IsChecked == true)
                key.SetValue(StartupName, Command);
            else if (key.GetValue(StartupName) as string == Command)
                key.DeleteValue(StartupName, false);
        }
        catch (Exception ex) when (IsRegistryError(ex))
        {
            Startup.IsChecked = Startup.IsChecked != true;
            MessageBox.Show(this, ex.Message, "Could not change sign-in preference");
        }
    }

    private void TogglePause(object sender, RoutedEventArgs e)
    {
        rates.Clear();
        SetStatus(Paused.IsChecked == true ? "Paused" : "Refreshing…", Brushes.LightSteelBlue);
    }

    private static bool IsTelemetryError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException;

    private async Task<bool> RefreshAsync(CancellationToken token)
    {
        var health = await client.GetFromJsonAsync<HealthResponse>("health", token);
        var stats = await client.GetFromJsonAsync<StatsResponse>("stats", token);
        if (Paused.IsChecked == true || token.IsCancellationRequested) return false;
        if (health?.Status != "healthy" || stats?.Device?.Status != "ready")
        {
            Unavailable("Detector unavailable");
            return false;
        }
        var active = health.UsingEdgeTpu && stats.Device.UsingEdgeTpu;
        Display(stats, active);
        return active;
    }

    private async Task PollAsync()
    {
        var token = stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (Paused.IsChecked != true)
                {
                    try
                    {
                        if (demo) Simulate();
                        else await RefreshAsync(token);
                    }
                    catch (Exception ex) when (IsTelemetryError(ex))
                    {
                        if (Paused.IsChecked != true && !token.IsCancellationRequested)
                            Unavailable(ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.ServiceUnavailable }
                                ? "Detector unavailable" : "No telemetry");
                    }
                }
                await Task.Delay(2000, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void SetStatus(string message, Brush color)
    {
        Status.Text = message;
        Status.Foreground = color;
        if (tray != null) tray.Text = $"{Title} • {message}";
    }

    private void Unavailable(string message)
    {
        SetStatus(message, Brushes.LightSalmon);
        Rate.Text = Average.Text = Temperature.Text = Count.Text = Uptime.Text = Model.Text = "—";
        Tail.Text = Failed.Text = Device.Text = Peak.Text = "";
        Timestamp.Text = "Retrying local service…";
        rates.Clear();
        DrawChart();
    }

    private void Display(StatsResponse stats, bool active)
    {
        SetStatus(active ? "Edge TPU active" : "Edge TPU inactive", active ? Brushes.Aquamarine : Brushes.LightSalmon);
        Rate.Text = $"{stats.InferencesPerSecond:N1}";
        Count.Text = $"{stats.TotalInferences:N0}";
        Failed.Text = $"{stats.FailedInferences:N0} failed";
        Failed.Foreground = stats.FailedInferences > 0 ? Brushes.LightSalmon : (Brush)FindResource("Secondary");
        var timing = stats.TotalInferences > 0 ? stats.LatencyMs : null;
        Average.Text = timing == null ? "—" : $"{timing.Average:N1} ms";
        Tail.Text = timing == null ? "No samples" : $"P95   {timing.P95:N1} ms";
        Temperature.Text = stats.Device?.TemperatureCelsius is double t ? $"{t:N1} °C" : "—";
        Device.Text = stats.Device?.Type ?? "Unknown device";
        Model.Text = stats.Device?.Model ?? "—";
        long minutes = stats.UptimeSeconds / 60;
        Uptime.Text = $"{minutes / 1440}d  {minutes / 60 % 24}h  {minutes % 60}m";
        Timestamp.Text = $"Updated {DateTime.Now:HH:mm:ss}";
        if (rates.Count == 60) rates.RemoveAt(0);
        rates.Add(stats.InferencesPerSecond);
        Peak.Text = $"Peak   {rates.Max():N1} / sec";
        DrawChart();
    }

    private void ResizeChart(object sender, SizeChangedEventArgs e) => DrawChart();

    private void DrawChart()
    {
        var points = new PointCollection();
        var scale = Math.Max(1, rates.DefaultIfEmpty().Max());
        var height = Line.ActualHeight;
        for (int i = 0; i < rates.Count; i++)
            points.Add(new Point(Line.ActualWidth * (60 - rates.Count + i) / 59,
                height - 2 - (height - 6) * rates[i] / scale));
        Line.Points = points;
        var fill = points.Clone();
        if (points.Count > 0)
        {
            fill.Add(new Point(Line.ActualWidth, height));
            fill.Add(new Point(points[0].X, height));
        }
        Area.Points = fill;
    }

    private double NextRate()
    {
        int n = tick++;
        return 4.4 + Math.Sin(n * 0.44) + Math.Cos(n * 1.74) * .6 + Math.Sin(n * .24) * 1.7 + (n % 17 == 0 ? 2 : 0);
    }

    private void Simulate() => Display(new StatsResponse
    {
        InferencesPerSecond = NextRate(),
        TotalInferences = 159840 + tick * 8,
        LatencyMs = new() { Average = 24.2, P95 = 28 },
        Device = new() { TemperatureCelsius = 48.3, Type = "Coral M.2 PCIe", Model = "efficientdet_lite0_320_ptq_edgetpu.tflite" },
        UptimeSeconds = 47440 + tick * 2
    }, true);

    private void Export(string path)
    {
        Simulate();
        Timestamp.Text = "Updated 14:32:08";
        Surface.Measure(new Size(840, double.PositiveInfinity));
        Surface.Arrange(new Rect(0, 0, 840, Surface.DesiredSize.Height));
        Surface.UpdateLayout();
        DrawChart();
        Surface.UpdateLayout();
        var image = new RenderTargetBitmap(1680, (int)Math.Ceiling(Surface.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        image.Render(Surface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(path);
        encoder.Save(output);
    }
}
