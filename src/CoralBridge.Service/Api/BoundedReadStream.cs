namespace CoralBridge.Api;

/// <summary>Leaves its source open while bounding streamed body bytes and idle reads.</summary>
public sealed class BoundedReadStream(Stream source, long maximumBytes, int idleTimeoutMs,
    CancellationToken deadline = default) : Stream
{
    private long _bytesRead;
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _bytesRead; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
        => throw new NotSupportedException("Only asynchronous body reads are supported.");
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline);
        timeout.CancelAfter(idleTimeoutMs);
        timeout.Token.ThrowIfCancellationRequested();
        var remaining = Math.Min(buffer.Length, maximumBytes - _bytesRead + 1);
        var count = await source.ReadAsync(buffer[..(int)remaining], timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        _bytesRead += count;
        if (_bytesRead > maximumBytes) throw new RequestBodyLimitException();
        return count;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

public sealed class RequestBodyLimitException : IOException;
