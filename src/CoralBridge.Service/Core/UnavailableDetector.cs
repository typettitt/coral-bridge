namespace CoralBridge.Core;

/// <summary>Reports initialization failure without initializing a fallback interpreter.</summary>
public sealed class UnavailableDetector(string modelName, string fault = "initialization_failed") : IObjectDetector
{
    public string ModelName { get; } = Path.GetFileName(modelName);
    public string ModelId => "";
    public bool UsingEdgeTpu => false;
    public bool IsReady => false;
    public string? Fault { get; } = fault;
    public int InputWidth => 0;
    public int InputHeight => 0;

    public DetectionResult Detect(ReadOnlySpan<byte> imageData, int originalWidth, int originalHeight,
        float confidenceThreshold = 0.45f, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DetectionResult.Fail("Detector is not ready.");
    }

    public void Dispose() { }
}
