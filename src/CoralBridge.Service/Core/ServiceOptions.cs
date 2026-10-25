using System.Net;

namespace CoralBridge.Core;

/// <summary>Validated service deployment and bounded request settings.</summary>
public sealed class ServiceOptions
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 5555;
    public bool RequireEdgeTpu { get; set; }
    public long MaxRequestBytes { get; set; } = 10 * 1024 * 1024;
    public long MaxImageBytes { get; set; } = 8 * 1024 * 1024;
    public int MaxImageDimension { get; set; } = 8192;
    public long MaxImagePixels { get; set; } = 16_000_000;
    public int MaxConcurrentRequests { get; set; } = 4;
    public int QueueTimeoutMs { get; set; } = 250;
    public int BodyReadTimeoutMs { get; set; } = 2000;
    public int BodyIdleTimeoutMs { get; set; } = 500;
    public float DefaultConfidence { get; set; } = 0.45f;

    public void Validate()
    {
        if (!IPAddress.TryParse(BindAddress, out _) || Port is < 1 or > 65535)
            throw new InvalidOperationException("CoralBridge requires a valid IP bind address and port.");
        if (MaxRequestBytes is < 1 or > 64 * 1024 * 1024 ||
            MaxImageBytes < 1 || MaxImageBytes > MaxRequestBytes ||
            MaxImageDimension is < 1 or > 8192 || MaxImagePixels is < 1 or > 16_000_000)
            throw new InvalidOperationException("CoralBridge image/request limits are invalid.");
        if (MaxConcurrentRequests is < 1 or > 4 || QueueTimeoutMs is < 1 or > 250 ||
            BodyReadTimeoutMs is < 1 or > 10_000 || BodyIdleTimeoutMs < 1 || BodyIdleTimeoutMs > BodyReadTimeoutMs)
            throw new InvalidOperationException("CoralBridge admission/time limits are invalid.");
        if (!float.IsFinite(DefaultConfidence) || DefaultConfidence is < 0 or > 1)
            throw new InvalidOperationException("CoralBridge confidence must be finite and in [0, 1].");
    }
}

/// <summary>Unique identity of this service process, stable across requests.</summary>
public sealed class ServiceIdentity
{
    public string InstanceId { get; } = Guid.NewGuid().ToString("N");
}
