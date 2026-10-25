using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Serialization;
using CoralBridge.Core;
using CoralBridge.Processing;
using Microsoft.AspNetCore.Http.Features;
using SixLabors.ImageSharp;

namespace CoralBridge.Api;

/// <summary>Bounded DeepStack-compatible endpoints with additive readiness metadata.</summary>
public static class Endpoints
{
    private static readonly string ServiceVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public static void MapEndpoints(this WebApplication app)
    {
        app.MapGet("/", () => Results.Ok(new ServiceInfo
        { Name = "CoralBridge", Version = ServiceVersion, Status = "running" }));
        app.MapGet("/health", HandleHealth);
        app.MapGet("/stats", (StatsCollector stats) => Results.Ok(stats.GetSnapshot()));
        app.MapPost("/v1/vision/detection", HandleDetection);
    }

    private static bool IsReady(IObjectDetector detector, ServiceOptions options)
        => detector.IsReady && detector.InputWidth > 0 && detector.InputHeight > 0 &&
            (!options.RequireEdgeTpu || detector.UsingEdgeTpu);

    private static IResult HandleHealth(IObjectDetector detector, ServiceOptions options, ServiceIdentity identity)
    {
        var ready = IsReady(detector, options);
        return Results.Json(new HealthResponse
        {
            Success = ready,
            Status = ready ? "healthy" : "unavailable",
            Version = ServiceVersion,
            Model = detector.ModelName,
            ModelId = detector.ModelId,
            InstanceId = identity.InstanceId,
            StrictTpu = options.RequireEdgeTpu,
            UsingEdgeTpu = detector.UsingEdgeTpu,
            InputWidth = detector.InputWidth,
            InputHeight = detector.InputHeight,
            Fault = ready ? null : "detector_not_ready"
        }, statusCode: ready ? 200 : 503);
    }

    private static async Task<IResult> HandleDetection(
        HttpRequest request, IObjectDetector detector, ServiceOptions options,
        ServiceIdentity identity, DetectionAdmission admission, DetectionMetrics metrics,
        ILogger<Program> logger)
    {
        var started = Stopwatch.GetTimestamp();
        double admissionMs = 0;
        var cancellationToken = request.HttpContext.RequestAborted;
        IResult Failure(int status, string category, string message)
        {
            metrics.RecordFailure(category);
            return Results.Json(new DeepStackResponse
            {
                Success = false,
                Error = message,
                InstanceId = identity.InstanceId,
                ModelId = detector.ModelId,
                UsingEdgeTpu = detector.UsingEdgeTpu,
                StrictTpu = options.RequireEdgeTpu
            }, statusCode: status);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsReady(detector, options))
                return Failure(503, "not_ready", "Detector is not ready.");
            using var admitted = admission.TryAdmit();
            admissionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (admitted is null) return Failure(503, "overload", "Detection capacity exceeded.");
            if (!request.HasFormContentType)
                return Failure(400, "invalid_request", "Send an image as multipart form data.");
            if (request.ContentLength > options.MaxRequestBytes)
                return Failure(413, "invalid_request", "Request exceeds the byte limit.");

            var originalBody = request.Body;
            IFormCollection form;
            using (var bodyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var boundedBody = new BoundedReadStream(originalBody, options.MaxRequestBytes,
                options.BodyIdleTimeoutMs, bodyTimeout.Token))
            {
                bodyTimeout.CancelAfter(options.BodyReadTimeoutMs);
                request.Body = boundedBody;
                request.HttpContext.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions
                {
                    MultipartBodyLengthLimit = options.MaxImageBytes,
                    MemoryBufferThreshold = 64 * 1024,
                    ValueCountLimit = 8,
                    ValueLengthLimit = 1024,
                    KeyLengthLimit = 128,
                    MultipartHeadersCountLimit = 16,
                    MultipartHeadersLengthLimit = 4096,
                    MultipartBoundaryLengthLimit = 128
                }));
                try
                {
                    // FormFeature aborts the connection when its supplied token is cancelled.
                    // Keep our time budget in the stream so it can produce an explicit 408.
                    form = await request.ReadFormAsync(cancellationToken);
                    // Include any trailing bytes after the multipart terminator in the whole-body budget.
                    await boundedBody.CopyToAsync(Stream.Null, bodyTimeout.Token);
                }
                finally { request.Body = originalBody; }
            }

            var confidence = options.DefaultConfidence;
            if (form.TryGetValue("min_confidence", out var values) &&
                (values.Count != 1 || !float.TryParse(values[0], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out confidence) || !float.IsFinite(confidence) || confidence is < 0 or > 1))
                return Failure(400, "invalid_request", "min_confidence must be finite and in [0, 1].");
            var file = form.Files.GetFile("image") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
                return Failure(400, "invalid_request", "No image provided.");
            if (file.Length > options.MaxImageBytes)
                return Failure(413, "invalid_request", "Image exceeds the byte limit.");

            var preprocessStarted = Stopwatch.GetTimestamp();
            await using var imageStream = file.OpenReadStream();
            var image = await ImagePreprocessor.PreprocessAsync(imageStream, detector.InputWidth,
                detector.InputHeight, options, cancellationToken);
            metrics.Record("preprocess", Stopwatch.GetElapsedTime(preprocessStarted).TotalMilliseconds);
            var queueStarted = Stopwatch.GetTimestamp();
            IDisposable? invocation;
            try { invocation = await admission.EnterInvocationAsync(cancellationToken); }
            finally { admissionMs += Stopwatch.GetElapsedTime(queueStarted).TotalMilliseconds; }
            using var invocationLease = invocation;
            if (invocation is null) return Failure(503, "overload", "Detection queue wait exceeded.");
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsReady(detector, options)) return Failure(503, "not_ready", "Detector is not ready.");
            var result = detector.Detect(image.Data, image.OriginalWidth, image.OriginalHeight,
                confidence, cancellationToken);
            if (!result.Success) return Failure(200, "inference", "Detection failed.");
            return Results.Ok(new DeepStackResponse
            {
                Success = true,
                InstanceId = identity.InstanceId,
                ModelId = detector.ModelId,
                UsingEdgeTpu = detector.UsingEdgeTpu,
                StrictTpu = options.RequireEdgeTpu,
                Predictions = result.Predictions.Select(d => new DeepStackPrediction
                {
                    Label = d.Label,
                    Confidence = d.Confidence,
                    XMin = d.XMin,
                    YMin = d.YMin,
                    XMax = d.XMax,
                    YMax = d.YMax
                }).ToList()
            });
        }
        catch (RequestBodyLimitException)
        {
            return Failure(413, "invalid_request", "Request exceeds the byte limit.");
        }
        catch (BadHttpRequestException ex)
        {
            return Failure(ex.StatusCode == 413 ? 413 : 400, "invalid_request", "Invalid request body.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(408, "timeout", "Request body read timed out.");
        }
        catch (OperationCanceledException)
        {
            return Failure(499, "cancelled", "Request cancelled.");
        }
        catch (Exception ex) when (ex is InvalidDataException or UnknownImageFormatException or InvalidImageContentException)
        {
            return Failure(400, "invalid_request", "Invalid or oversized image/form data.");
        }
        catch (Exception)
        {
            logger.LogError("Detection request failed with an internal error.");
            return Failure(200, "internal", "Detection failed.");
        }
        finally
        {
            metrics.Record("admission", admissionMs);
            metrics.Record("request_total", Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}

#region Response Models

/// <summary>
/// Service information response
/// </summary>
public record ServiceInfo
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }
}

/// <summary>
/// Health check response
/// </summary>
public record HealthResponse
{
    [JsonPropertyName("success")]
    public bool Success { get; init; }

    [JsonPropertyName("instance_id")]
    public string InstanceId { get; init; } = "";

    [JsonPropertyName("model_id")]
    public string ModelId { get; init; } = "";

    [JsonPropertyName("strict_tpu")]
    public bool StrictTpu { get; init; }

    [JsonPropertyName("fault")]
    public string? Fault { get; init; }

    [JsonPropertyName("status")]
    public required string Status { get; init; }

    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("model")]
    public required string Model { get; init; }

    [JsonPropertyName("using_edgetpu")]
    public required bool UsingEdgeTpu { get; init; }

    [JsonPropertyName("input_width")]
    public required int InputWidth { get; init; }

    [JsonPropertyName("input_height")]
    public required int InputHeight { get; init; }
}

/// <summary>
/// DeepStack-compatible detection response
/// </summary>
public record DeepStackResponse
{
    [JsonPropertyName("strict_tpu")]
    public bool StrictTpu { get; init; }

    [JsonPropertyName("instance_id")]
    public string InstanceId { get; init; } = "";

    [JsonPropertyName("model_id")]
    public string ModelId { get; init; } = "";

    [JsonPropertyName("using_edgetpu")]
    public bool UsingEdgeTpu { get; init; }

    [JsonPropertyName("success")]
    public required bool Success { get; init; }

    [JsonPropertyName("predictions")]
    public List<DeepStackPrediction>? Predictions { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }
}

/// <summary>
/// DeepStack-compatible prediction format
/// </summary>
public record DeepStackPrediction
{
    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("confidence")]
    public required float Confidence { get; init; }

    [JsonPropertyName("x_min")]
    public required int XMin { get; init; }

    [JsonPropertyName("y_min")]
    public required int YMin { get; init; }

    [JsonPropertyName("x_max")]
    public required int XMax { get; init; }

    [JsonPropertyName("y_max")]
    public required int YMax { get; init; }
}

#endregion
