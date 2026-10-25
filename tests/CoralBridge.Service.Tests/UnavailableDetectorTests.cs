using CoralBridge.Core;
using Xunit;

namespace CoralBridge.Service.Tests;

public class UnavailableDetectorTests
{
    [Fact]
    public void InitializationFailureIsExplicitAndNeverFallback()
    {
        using IObjectDetector detector = new UnavailableDetector("models/example.tflite");
        Assert.False(detector.IsReady);
        Assert.False(detector.UsingEdgeTpu);
        Assert.Equal("initialization_failed", detector.Fault);
        Assert.Equal("example.tflite", detector.ModelName);
        Assert.False(detector.Detect([], 1, 1).Success);
    }

    [Fact]
    public void CancellationPreventsAttempt()
    {
        using var detector = new UnavailableDetector("example.tflite");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => detector.Detect([], 1, 1, cancellationToken: cancelled.Token));
    }
}
