using LogTide.SDK.Exceptions;
using LogTide.SDK.Internal;

namespace LogTide.SDK.Transport;

/// <summary>One buffered entry, with the bytes it will take in a request.</summary>
internal readonly record struct Queued<T>(long Seq, T Value, byte[] Body);

internal sealed record SendLimits(
    int BatchSize, int MaxCount, long MaxBytes, int MaxBatchBytes, int EnvelopeBytes, int MaxRetries,
    TimeSpan RetryDelay, TimeSpan RequestTimeout);

/// <summary>What a queue tells its owner, for the metrics.</summary>
internal interface ISendObserver
{
    void Sent(int count, double latencyMs);
    void Dropped(int count);
    void Failed();
    void Retried();
    void BreakerOpened();
}

/// <summary>
/// The buffer of logs, or of spans, and what gets it to the server: oldest first, one request at a time,
/// kept while it cannot be delivered and split when the server refuses it.
/// </summary>
internal sealed class SendQueue<T> : IDisposable
{
    private const int MaxEntriesPerRequest = 1000;
    private const int MaxSplits = 64;
    // two batches of this size or more, refused down to their last entry, mean the server refuses everything
    private const int RefusalsToStopSplitting = 2;
    private const int SmallestBatchThatCounts = 10;
    private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);

    // what the pieces of one original batch share
    private sealed class Budget(int size)
    {
        public int Size { get; } = size;
        public int Splits;
        public int Pieces = 1;
        /// <summary>Some of it was accepted, or was lost for another reason: not refused in full.</summary>
        public bool NotAllRefused;
    }

    // a batch taken from the buffer: it keeps its contents until it is delivered or given up
    private sealed class Batch(List<Queued<T>> items, Budget budget)
    {
        public List<Queued<T>> Items { get; } = items;
        public Budget Budget { get; } = budget;
        public int Attempts;
    }

    private enum Outcome { Done, Failed }

    private readonly Func<IReadOnlyList<Queued<T>>, CancellationToken, Task> _send;
    private readonly SendLimits _limits;
    private readonly ISendObserver _observer;
    private readonly TimeProvider _time;
    private readonly bool _debug;

    private readonly object _lock = new();
    private readonly LinkedList<Batch> _front = new();
    private readonly Queue<Queued<T>> _buffer = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _abandon = new();
    private readonly ITimer _wake;

    private int _count;
    private long _bytes;
    private long _lastSeq;
    private long _drainTo;
    private long _resumeAt;
    private int _failures;
    private bool _full;
    private bool _warnedAuth;
    private int _refusedInFull;
    private volatile bool _closed;
    private int _kicked;
    private int _pumps;

    public CircuitBreaker Breaker { get; }

    public SendQueue(Func<IReadOnlyList<Queued<T>>, CancellationToken, Task> send, SendLimits limits,
        CircuitBreaker breaker, ISendObserver observer, TimeProvider time, bool debug)
    {
        _send = send;
        _limits = limits;
        Breaker = breaker;
        _observer = observer;
        _time = time;
        _debug = debug;
        _wake = time.CreateTimer(_ => Kick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>True while a send is running or about to.</summary>
    public bool Busy => Volatile.Read(ref _pumps) > 0;

    private int BatchSize => Math.Clamp(_limits.BatchSize, 1, MaxEntriesPerRequest);

    /// <summary>Take in one entry. Returns at once, and never throws.</summary>
    public void Add(T value, byte[] body)
    {
        bool full;
        lock (_lock)
        {
            // larger than the whole buffer: keeping it would cost everything else
            if (_closed || body.Length > _limits.MaxBytes)
            {
                _observer.Dropped(1);
                return;
            }
            _buffer.Enqueue(new Queued<T>(++_lastSeq, value, body));
            _count++;
            _bytes += body.Length;
            Trim();
            full = _buffer.Count >= BatchSize;
        }
        if (full) Kick();
    }

    /// <summary>Send everything buffered by now, without waiting for it.</summary>
    public void Drain()
    {
        lock (_lock)
        {
            if (_count == 0) return;
            _drainTo = _lastSeq;
        }
        Kick();
    }

    // the oldest go first, those of a batch waiting to be sent again before the rest
    private void Trim()
    {
        var dropped = 0;
        while (_count > _limits.MaxCount || _bytes > _limits.MaxBytes)
        {
            Queued<T> oldest;
            if (_front.First is { } node)
            {
                oldest = node.Value.Items[0];
                node.Value.Items.RemoveAt(0);
                node.Value.Budget.NotAllRefused = true;
                if (node.Value.Items.Count == 0)
                {
                    node.Value.Budget.Pieces--;
                    _front.RemoveFirst();
                }
            }
            else if (!_buffer.TryDequeue(out oldest)) break;
            _count--;
            _bytes -= oldest.Body.Length;
            dropped++;
        }
        if (dropped == 0)
        {
            _full = false;
            return;
        }
        _observer.Dropped(dropped);
        if (_debug && !_full) Console.WriteLine("[LogTide] Buffer full, dropping the oldest entries");
        _full = true;
    }

    private Batch? Take()
    {
        lock (_lock)
        {
            Batch batch;
            if (_front.First is { } node)
            {
                batch = node.Value;
                _front.RemoveFirst();
            }
            else
            {
                if (!(_buffer.Count >= BatchSize || (_buffer.TryPeek(out var head) && head.Seq <= _drainTo)))
                    return null;
                var items = new List<Queued<T>>();
                long size = _limits.EnvelopeBytes;
                while (items.Count < BatchSize && _buffer.TryPeek(out var next))
                {
                    // one entry over the limit goes alone
                    if (items.Count > 0 && size + next.Body.Length + 1 > _limits.MaxBatchBytes) break;
                    size += next.Body.Length + 1;
                    items.Add(_buffer.Dequeue());
                }
                batch = new Batch(items, new Budget(items.Count));
            }
            // the batch being sent is outside the limits until it comes back
            _count -= batch.Items.Count;
            _bytes -= batch.Items.Sum(i => (long)i.Body.Length);
            return batch;
        }
    }

    private void Return(params Batch[] batches)
    {
        lock (_lock)
        {
            for (var i = batches.Length - 1; i >= 0; i--)
            {
                _front.AddFirst(batches[i]);
                _count += batches[i].Items.Count;
                _bytes += batches[i].Items.Sum(x => (long)x.Body.Length);
            }
            Trim();
        }
    }

    private TimeSpan Pause()
    {
        lock (_lock)
        {
            var left = _resumeAt == 0 ? TimeSpan.Zero : _time.GetElapsedTime(_time.GetTimestamp(), _resumeAt);
            var closed = Breaker.RetryIn;
            var wait = left > closed ? left : closed;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    private bool HasWork()
    {
        lock (_lock)
            return _front.Count > 0 || _buffer.Count >= BatchSize
                || (_buffer.TryPeek(out var head) && head.Seq <= _drainTo);
    }

    private void Kick()
    {
        if (_closed || Interlocked.Exchange(ref _kicked, 1) == 1) return;
        Interlocked.Increment(ref _pumps);
        // the request belongs to no caller: not to the trace or scope of whoever filled the buffer
        if (ExecutionContext.IsFlowSuppressed()) _ = Task.Run(PumpAsync);
        else using (ExecutionContext.SuppressFlow()) _ = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        var again = false;
        try
        {
            Interlocked.Exchange(ref _kicked, 0);
            // whoever holds it looks for more work when done
            if (!await _sending.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                while (!_closed)
                {
                    var wait = Pause();
                    if (wait > TimeSpan.Zero)
                    {
                        if (HasWork()) _wake.Change(wait, Timeout.InfiniteTimeSpan);
                        return;
                    }
                    if (Take() is not { } batch) break;
                    await SendAsync(batch, forced: false).ConfigureAwait(false);
                }
            }
            finally
            {
                _sending.Release();
                again = !_closed && Pause() == TimeSpan.Zero && HasWork();
            }
        }
        catch (Exception e)
        {
            if (_debug) Console.WriteLine($"[LogTide] Send failed: {e.Message}");
        }
        finally
        {
            if (again) Kick();
            Interlocked.Decrement(ref _pumps);
        }
    }

    private async Task<Outcome> SendAsync(Batch batch, bool forced)
    {
        // an attempt forced while the breaker is open is extra: it costs no retry
        var whileOpen = Breaker.State == Enums.CircuitState.Open;
        if (!whileOpen) Breaker.CanAttempt();

        var started = _time.GetTimestamp();
        try
        {
            using var timeout = new CancellationTokenSource(_limits.RequestTimeout, _time);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _abandon.Token);
            await _send(batch.Items, cancel.Token).WaitAsync(cancel.Token).ConfigureAwait(false);
            Succeeded();
            // the server takes entries: splitting is worth it again
            batch.Budget.NotAllRefused = true;
            batch.Budget.Pieces--;
            _refusedInFull = 0;
            _observer.Sent(batch.Items.Count, _time.GetElapsedTime(started).TotalMilliseconds);
            return Outcome.Done;
        }
        catch (ApiException e) when (e.StatusCode is 400 or 413)
        {
            // the server answered: nothing is wrong with the connection
            _observer.Failed();
            Succeeded();
            Split(batch);
            return Outcome.Done;
        }
        catch (ApiException e) when (!e.IsRetryable)
        {
            _observer.Failed();
            Breaker.EndProbe();
            batch.Budget.NotAllRefused = true;
            batch.Budget.Pieces--;
            _observer.Dropped(batch.Items.Count);
            if (e.StatusCode is 401 or 403 && !_warnedAuth)
            {
                _warnedAuth = true;
                if (_debug) Console.WriteLine($"[LogTide] The API key was refused (HTTP {e.StatusCode}), dropping");
            }
            return Outcome.Done;
        }
        catch (Exception e)
        {
            if (_abandon.IsCancellationRequested)
            {
                _observer.Dropped(batch.Items.Count);
                return Outcome.Failed;
            }
            _observer.Failed();
            if (!(forced && whileOpen) && Breaker.RecordFailure()) _observer.BreakerOpened();
            if (!(forced && whileOpen)) batch.Attempts++;

            lock (_lock)
            {
                _failures++;
                var pause = (e as ApiException)?.RetryAfterMs is { } ms
                    ? TimeSpan.FromMilliseconds(Math.Min(ms, MaxRetryAfter.TotalMilliseconds))
                    : Backoff(_failures);
                _resumeAt = pause > TimeSpan.Zero
                    ? _time.GetTimestamp() + (long)(pause.TotalSeconds * _time.TimestampFrequency)
                    : 0;
                // after an outage, everything that waited goes
                _drainTo = _lastSeq;
            }

            if (batch.Attempts > _limits.MaxRetries)
            {
                batch.Budget.NotAllRefused = true;
                batch.Budget.Pieces--;
                _observer.Dropped(batch.Items.Count);
                if (_debug) Console.WriteLine($"[LogTide] Giving up on {batch.Items.Count} entries: {e.Message}");
            }
            else
            {
                _observer.Retried();
                Return(batch);
            }
            return Outcome.Failed;
        }
    }

    private void Succeeded()
    {
        Breaker.RecordSuccess();
        lock (_lock)
        {
            _failures = 0;
            _resumeAt = 0;
        }
    }

    private TimeSpan Backoff(int failures)
    {
        var full = _limits.RetryDelay.TotalMilliseconds * Math.Pow(2, Math.Min(failures - 1, 20));
        return TimeSpan.FromMilliseconds(Math.Min(full, MaxPause.TotalMilliseconds)
            * (0.8 + 0.2 * Random.Shared.NextDouble()));
    }

    // halves, until the entry the server will not take is alone
    private void Split(Batch batch)
    {
        var refusing = _refusedInFull >= RefusalsToStopSplitting;
        if (refusing || batch.Items.Count == 1 || batch.Budget.Splits >= MaxSplits)
        {
            _observer.Dropped(batch.Items.Count);
            var budget = batch.Budget;
            if (--budget.Pieces > 0 || budget.NotAllRefused || budget.Size < SmallestBatchThatCounts || refusing)
                return;
            if (++_refusedInFull == RefusalsToStopSplitting && _debug)
                Console.WriteLine("[LogTide] The server refuses everything: batches are dropped whole until it takes one");
            return;
        }
        batch.Budget.Splits++;
        batch.Budget.Pieces++;
        var half = batch.Items.Count / 2;
        Return(new Batch(batch.Items.GetRange(0, half), batch.Budget),
            new Batch(batch.Items.GetRange(half, batch.Items.Count - half), batch.Budget));
    }

    private bool Waiting(long target)
    {
        lock (_lock) return _front.Count > 0 || (_buffer.TryPeek(out var head) && head.Seq <= target);
    }

    /// <summary>
    /// Send what is buffered now, trying at least once whatever the breaker says. Returns when it has
    /// gone, when waiting longer is pointless, or after <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken, bool once = false)
    {
        var started = _time.GetTimestamp();
        TimeSpan Left()
        {
            var left = timeout - _time.GetElapsedTime(started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        long target;
        lock (_lock)
        {
            target = _lastSeq;
            _drainTo = target;
        }
        if (_closed) return !Waiting(target);
        if (!await _sending.WaitAsync(timeout, cancellationToken).ConfigureAwait(false)) return false;

        var release = true;
        try
        {
            var forced = true;
            while (Waiting(target))
            {
                if (!forced)
                {
                    var wait = Pause();
                    if (Breaker.State == Enums.CircuitState.Open || wait > Left()) return false;
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
                }
                if (Take() is not { } batch) break;
                var send = SendAsync(batch, forced);
                try
                {
                    var outcome = await send.WaitAsync(Left(), _time, cancellationToken).ConfigureAwait(false);
                    if (once && outcome == Outcome.Failed) return false;
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException && !send.IsCompleted)
                {
                    // the request goes on, and lets the next one in when it ends
                    release = false;
                    _ = send.ContinueWith(_ =>
                    {
                        _sending.Release();
                        Kick();
                    }, TaskScheduler.Default);
                    cancellationToken.ThrowIfCancellationRequested();
                    return false;
                }
                forced = false;
            }
            return true;
        }
        finally
        {
            if (release)
            {
                _sending.Release();
                if (HasWork()) Kick();
            }
        }
    }

    /// <summary>Give up what is left, abandon the request in flight and count both as dropped.</summary>
    public async Task CloseAsync()
    {
        _closed = true;
        _wake.Dispose();
        _abandon.Cancel();
        if (await _sending.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false)) _sending.Release();
        lock (_lock)
        {
            if (_count > 0) _observer.Dropped(_count);
            _front.Clear();
            _buffer.Clear();
            _count = 0;
            _bytes = 0;
        }
    }

    public void Dispose() => CloseAsync().GetAwaiter().GetResult();
}
