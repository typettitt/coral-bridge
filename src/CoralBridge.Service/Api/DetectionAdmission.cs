using CoralBridge.Core;

namespace CoralBridge.Api;

/// <summary>Bounds admitted requests before body buffering and serializes invocation.</summary>
public sealed class DetectionAdmission(ServiceOptions options) : IDisposable
{
    private readonly SemaphoreSlim _requests = new(options.MaxConcurrentRequests);
    private readonly SemaphoreSlim _invocation = new(1);

    public IDisposable? TryAdmit() => _requests.Wait(0) ? new Lease(_requests) : null;

    public async Task<IDisposable?> EnterInvocationAsync(CancellationToken cancellationToken)
        => await _invocation.WaitAsync(options.QueueTimeoutMs, cancellationToken)
            ? new Lease(_invocation) : null;

    public void Dispose()
    {
        _requests.Dispose();
        _invocation.Dispose();
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) semaphore.Release();
        }
    }
}
