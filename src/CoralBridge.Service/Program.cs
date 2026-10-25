using CoralBridge.Api;
using CoralBridge.Core;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.AspNetCore.Http.Features;
using System.Net;

namespace CoralBridge;

public class Program
{
    public static void Main(string[] args)
    {
        var options = new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = WindowsServiceHelpers.IsWindowsService()
                ? AppContext.BaseDirectory
                : default
        };

        var builder = WebApplication.CreateBuilder(options);

        // Configure Windows Service
        builder.Host.UseWindowsService();

        var serviceOptions = builder.Configuration.GetSection("CoralBridge").Get<ServiceOptions>() ?? new();
        serviceOptions.Validate();

        // A single explicit listener prevents a staged instance inheriting the production port.
        builder.WebHost.ConfigureKestrel(serverOptions =>
        {
            serverOptions.Listen(IPAddress.Parse(serviceOptions.BindAddress), serviceOptions.Port);
            serverOptions.Limits.MaxRequestBodySize = serviceOptions.MaxRequestBytes;
            serverOptions.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            serverOptions.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
        });
        builder.Services.Configure<FormOptions>(form =>
        {
            form.MultipartBodyLengthLimit = serviceOptions.MaxImageBytes;
            form.ValueLengthLimit = 1024;
            form.ValueCountLimit = 8;
            form.MultipartHeadersCountLimit = 16;
            form.MultipartHeadersLengthLimit = 4096;
            form.MemoryBufferThreshold = 64 * 1024;
        });
        builder.Services.AddSingleton(serviceOptions);
        builder.Services.AddSingleton<ServiceIdentity>();
        builder.Services.AddSingleton<DetectionAdmission>();
        builder.Services.AddSingleton<DetectionMetrics>();

        // Get configuration
        var config = builder.Configuration;
        var modelPath = config["CoralBridge:ModelPath"]
            ?? "models/ssd_mobilenet_v1_coco_quant_postprocess_edgetpu.tflite";

        // Resolve model path relative to content root
        if (!Path.IsPathRooted(modelPath))
        {
            var resolvedPath = Path.Combine(builder.Environment.ContentRootPath, modelPath);

            // If path doesn't exist and looks like a dev path (../../), try the deployment path
            if (!File.Exists(resolvedPath) && modelPath.Contains(".."))
            {
                var modelFileName = Path.GetFileName(modelPath);
                var deploymentPath = Path.Combine(builder.Environment.ContentRootPath, "models", modelFileName);
                if (File.Exists(deploymentPath))
                {
                    resolvedPath = deploymentPath;
                }
            }

            modelPath = resolvedPath;
        }

        // Register the stats collector as a singleton
        builder.Services.AddSingleton<StatsCollector>();

        // Register the object detector as a singleton
        builder.Services.AddSingleton<IObjectDetector>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<EdgeTpuDetector>>();
            var statsCollector = sp.GetRequiredService<StatsCollector>();
            try
            {
                return new EdgeTpuDetector(modelPath, logger, statsCollector,
                    serviceOptions.RequireEdgeTpu, sp.GetRequiredService<DetectionMetrics>());
            }
            catch (Exception error)
            {
                logger.LogError("Detector initialization failed ({Category})", error.GetType().Name);
                statsCollector.SetUnavailable();
                return new UnavailableDetector(Path.GetFileName(modelPath));
            }
        });

        var app = builder.Build();

        // Initialize once before serving health; a failed detector remains explicitly unready.
        _ = app.Services.GetRequiredService<IObjectDetector>();

        // Map API endpoints
        app.MapEndpoints();

        // Log startup info
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        logger.LogInformation("CoralBridge starting...");
        logger.LogInformation("Model path: {ModelPath}", modelPath);
        logger.LogInformation("Listening on: http://{Address}:{Port}", serviceOptions.BindAddress, serviceOptions.Port);

        app.Run();
    }
}
