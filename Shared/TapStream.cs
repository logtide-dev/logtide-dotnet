using System.Diagnostics;

namespace LogTide.SDK.AI.Hooks;

/// <summary>
/// Hands the response body to the client unchanged and unbuffered, showing each piece to the exchange
/// as the client reads it.
/// </summary>
internal sealed class TapStream(Stream inner, Exchange exchange) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override bool CanTimeout => inner.CanTimeout;
    public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read;
        var started = Stopwatch.GetTimestamp();
        try
        {
            read = inner.Read(buffer);
        }
        catch (Exception e)
        {
            Failed(e, default, started);
            throw;
        }
        Seen(buffer[..read], buffer.Length);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read;
        var started = Stopwatch.GetTimestamp();
        try
        {
            read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Failed(e, cancellationToken, started);
            throw;
        }
        Seen(buffer.Span[..read], buffer.Length);
        return read;
    }

    private void Seen(ReadOnlySpan<byte> data, int asked)
    {
        if (data.Length > 0) exchange.Data(data);
        else if (asked > 0) exchange.Complete();
    }

    private void Failed(Exception error, CancellationToken token, long started)
    {
        // the token of the call tells a caller's cancellation from a timeout of the client's own
        var cancelled = AiContext.CallerToken is { } caller
            ? caller.IsCancellationRequested
            : token.IsCancellationRequested && !Exchange.TimedOut(started, exchange.IdleTimeout);
        exchange.Fail(error, cancelled);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            exchange.Complete();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        exchange.Complete();
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
