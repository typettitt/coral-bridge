using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CoralBridge.Api;
using CoralBridge.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace CoralBridge.Service.Tests;

public sealed class EndpointTests
{
    [Fact]
    public async Task EmptySuccessIncludesStableInstanceAndModelIdentity()
    {
        await using var host = await Host.Create();
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal(0, result.GetProperty("predictions").GetArrayLength());
        var health = await host.Client.GetFromJsonAsync<JsonElement>("/health");
        Assert.Equal(health.GetProperty("instance_id").GetString(), result.GetProperty("instance_id").GetString());
        Assert.Equal("test-sha", result.GetProperty("model_id").GetString());
        Assert.Equal(0.45f, host.Detector.Confidence);
        Assert.Equal(1, host.Detector.Calls);
        var metrics = host.App.Services.GetRequiredService<DetectionMetrics>().Snapshot();
        Assert.Equal(1, metrics.TimingMs["admission"].Count);
        Assert.Equal(1, metrics.TimingMs["request_total"].Count);
    }

    [Fact]
    public async Task InferenceFailureKeepsLegacy200WithoutLeakingDetails()
    {
        await using var host = await Host.Create(new FakeDetector { Result = DetectionResult.Fail("private/model/path") });
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"success\":false", body);
        Assert.DoesNotContain("private", body);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-0.1")]
    [InlineData("1.01")]
    [InlineData("0,4")]
    [InlineData("garbage")]
    public async Task InvalidConfidenceNeverInvokes(string confidence)
    {
        await using var host = await Host.Create();
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form(confidence));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Theory]
    [InlineData("0", 0f)]
    [InlineData("1", 1f)]
    [InlineData("0.7", .7f)]
    public async Task ConfidenceUsesInvariantInclusiveRange(string input, float expected)
    {
        await using var host = await Host.Create();
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form(input));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expected, host.Detector.Confidence);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task StrictModeRejectsCpuAndUnavailable(bool tpu, bool ready)
    {
        await using var host = await Host.Create(new FakeDetector { UsingEdgeTpu = tpu, IsReady = ready }, new ServiceOptions { RequireEdgeTpu = true });
        using var health = await host.Client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        using var result = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Fact]
    public async Task ExplicitCompatibilityModeAllowsExistingCpuClient()
    {
        await using var host = await Host.Create(new FakeDetector { UsingEdgeTpu = false });
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task KnownRequestLengthIsRejectedBeforeBodyConsumption()
    {
        await using var host = await Host.Create(options: new ServiceOptions { MaxRequestBytes = 100 });
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Fact]
    public async Task FileLimitAndImageDimensionLimitRejectBeforeInvoke()
    {
        await using var limitedFile = await Host.Create(options: new ServiceOptions { MaxImageBytes = 8 });
        using var fileResponse = await limitedFile.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.BadRequest, fileResponse.StatusCode);
        Assert.Equal(0, limitedFile.Detector.Calls);
        await using var limitedDimensions = await Host.Create(options: new ServiceOptions { MaxImageDimension = 1 });
        using var dimResponse = await limitedDimensions.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.BadRequest, dimResponse.StatusCode);
        Assert.Equal(0, limitedDimensions.Detector.Calls);
    }

    [Fact]
    public async Task InvalidImageAndMissingFormAreExplicitErrors()
    {
        await using var host = await Host.Create();
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1, 2, 3]), "image", "secret-name.jpg");
        using var invalid = await host.Client.PostAsync("/v1/vision/detection", form);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.DoesNotContain("secret-name", await invalid.Content.ReadAsStringAsync());
        using var missing = await host.Client.PostAsync("/v1/vision/detection", new StringContent("data"));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Fact]
    public async Task SaturationRejectsBeforeReadingAndRestoresCapacity()
    {
        await using var host = await Host.Create();
        var admission = host.App.Services.GetRequiredService<DetectionAdmission>();
        var leases = Enumerable.Range(0, 4).Select(_ => admission.TryAdmit()!).ToArray();
        try
        {
            var context = await host.App.GetTestServer().SendAsync(ctx =>
            {
                ctx.Request.Method = "POST";
                ctx.Request.Path = "/v1/vision/detection";
                ctx.Request.ContentType = "multipart/form-data; boundary=x";
                ctx.Request.Body = new NeverReadStream();
            });
            Assert.Equal(503, context.Response.StatusCode);
            Assert.Equal(0, host.Detector.Calls);
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task InvocationQueueWaitIsBoundedAndDoesNotInvoke()
    {
        await using var host = await Host.Create(options: new ServiceOptions { QueueTimeoutMs = 40 });
        using var held = await host.App.Services.GetRequiredService<DetectionAdmission>().EnterInvocationAsync(default);
        var watch = Stopwatch.StartNew();
        using var response = await host.Client.PostAsync("/v1/vision/detection", Form());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.InRange(watch.ElapsedMilliseconds, 20, 1500);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Theory]
    [InlineData(400, 30, 1000)]
    [InlineData(10, 100, 60)]
    public async Task IdleAndTricklingBodiesHaveBoundedDeadlines(int delayMs, int idleMs, int totalMs)
    {
        await using var host = await Host.Create(options: new ServiceOptions { BodyIdleTimeoutMs = idleMs, BodyReadTimeoutMs = totalMs });
        var watch = Stopwatch.StartNew();
        var context = await host.App.GetTestServer().SendAsync(ctx =>
        {
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/v1/vision/detection";
            ctx.Request.ContentType = "multipart/form-data; boundary=x";
            ctx.Request.Body = new SlowStream(delayMs);
        });
        Assert.Equal(408, context.Response.StatusCode);
        Assert.InRange(watch.ElapsedMilliseconds, 15, 1500);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Fact]
    public async Task UnknownLengthBodyStillHasByteLimit()
    {
        await using var host = await Host.Create(options: new ServiceOptions { MaxRequestBytes = 32 });
        var context = await host.App.GetTestServer().SendAsync(ctx =>
        {
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/v1/vision/detection";
            ctx.Request.ContentType = "multipart/form-data; boundary=x";
            ctx.Request.Body = new MemoryStream(Encoding.ASCII.GetBytes("--x\r\nContent-Disposition: form-data; name=\"image\"; filename=\"x\"\r\n\r\n" + new string('x', 100)));
        });
        Assert.Equal(413, context.Response.StatusCode);
        Assert.Equal(0, host.Detector.Calls);
    }

    [Fact]
    public async Task CancellationWhileQueuedPreventsInvocation()
    {
        await using var host = await Host.Create();
        using var held = await host.App.Services.GetRequiredService<DetectionAdmission>().EnterInvocationAsync(default);
        using var cancellation = new CancellationTokenSource(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await host.Client.PostAsync("/v1/vision/detection", Form(), cancellation.Token));
        Assert.Equal(0, host.Detector.Calls);
    }

    internal static MultipartFormDataContent Form(string? confidence = null)
    {
        using var image = new Image<Rgb24>(2, 1, new Rgb24(10, 20, 30));
        using var bytes = new MemoryStream();
        image.SaveAsPng(bytes);
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes.ToArray()), "image", "private.png");
        if (confidence is not null) form.Add(new StringContent(confidence), "min_confidence");
        return form;
    }

    private sealed class Host(WebApplication app, FakeDetector detector) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;
        public FakeDetector Detector { get; } = detector;
        public HttpClient Client { get; } = app.GetTestClient();
        public static async Task<Host> Create(FakeDetector? detector = null, ServiceOptions? options = null)
        {
            detector ??= new FakeDetector();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<IObjectDetector>(detector);
            builder.Services.AddSingleton(options ?? new ServiceOptions());
            builder.Services.AddSingleton<ServiceIdentity>();
            builder.Services.AddSingleton<DetectionAdmission>();
            builder.Services.AddSingleton<DetectionMetrics>();
            builder.Services.AddSingleton<StatsCollector>();
            var app = builder.Build();
            app.MapEndpoints();
            await app.StartAsync();
            return new Host(app, detector);
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.DisposeAsync(); }
    }

    private sealed class FakeDetector : IObjectDetector
    {
        public bool UsingEdgeTpu { get; init; } = true;
        public bool IsReady { get; init; } = true;
        public string ModelName => "test.tflite";
        public string ModelId => "test-sha";
        public int InputWidth => 2;
        public int InputHeight => 1;
        public int Calls { get; private set; }
        public float Confidence { get; private set; }
        public DetectionResult Result { get; init; } = DetectionResult.Ok([]);
        public DetectionResult Detect(ReadOnlySpan<byte> data, int width, int height, float confidenceThreshold = .45f, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            Confidence = confidenceThreshold;
            Assert.Equal(new byte[] { 10, 20, 30, 10, 20, 30 }, data.ToArray());
            return Result;
        }
        public void Dispose() { }
    }

    private sealed class NeverReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Body must not be read before admission.");
    }

    private sealed class SlowStream(int delayMs) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delayMs, cancellationToken);
            buffer.Span[0] = (byte)'x';
            return 1;
        }
    }
}
