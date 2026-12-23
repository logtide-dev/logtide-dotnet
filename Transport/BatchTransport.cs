using LogTide.SDK.Enums;
using LogTide.SDK.Internal;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.Transport;

/// <summary>Buffers logs and spans, separately, and delivers them.</summary>
internal sealed class BatchTransport : IDisposable, IAsyncDisposable
{
    private readonly ClientOptions _options;
    private readonly TimeProvider _time;
    private readonly SendQueue<LogEntry> _logs;
    private readonly SendQueue<Span>? _spans;
    private readonly ITimer _flushTimer;
    private readonly object _metricsLock = new();
    private readonly Queue<double> _latency = new();
    private ClientMetrics _metrics = new();
    private int _warnedAuth;
    private int _disposed; // 0 = not disposed, 1 = disposed; accessed via Interlocked

    public BatchTransport(ILogTransport logTransport, ISpanTransport? spanTransport, ClientOptions options,
        TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;

        _logs = new SendQueue<LogEntry>(
            logTransport is IRawTransport raw
                ? (items, ct) => raw.SendRawAsync(items.Select(i => i.Body).ToList(), ct)
                : (items, ct) => logTransport.SendAsync(items.Select(i => i.Value).ToList(), ct),
            Limits((logTransport as IRawTransport)?.EnvelopeBytes ?? 11), Breaker(),
            new Observer(this, spans: false), _time, options.Debug);

        if (spanTransport != null)
        {
            _spans = new SendQueue<Span>(
                spanTransport is IRawTransport rawSpans
                    ? (items, ct) => rawSpans.SendRawAsync(items.Select(i => i.Body).ToList(), ct)
                    : (items, ct) => spanTransport.SendSpansAsync(items.Select(i => i.Value).ToList(), ct),
                Limits((spanTransport as IRawTransport)?.EnvelopeBytes ?? 0), Breaker(),
                new Observer(this, spans: true), _time, options.Debug);
        }

        var interval = TimeSpan.FromMilliseconds(Math.Max(1, options.FlushIntervalMs));
        _flushTimer = _time.CreateTimer(_ =>
        {
            _logs.Drain();
            _spans?.Drain();
        }, null, interval, interval);
    }

    private SendLimits Limits(int envelope) => new(
        _options.BatchSize,
        Math.Max(1, _options.MaxBufferSize),
        Math.Max(1, _options.MaxBufferBytes),
        Math.Max(1, _options.MaxBatchBytes),
        envelope,
        Math.Max(0, _options.MaxRetries),
        TimeSpan.FromMilliseconds(Math.Max(0, _options.RetryDelayMs)),
        TimeSpan.FromSeconds(_options.HttpTimeoutSeconds > 0 ? _options.HttpTimeoutSeconds : 30));

    private CircuitBreaker Breaker() =>
        new(_options.CircuitBreakerThreshold, _options.CircuitBreakerResetMs, _time);

    private TimeSpan FlushTimeout => TimeSpan.FromMilliseconds(Math.Max(0, _options.FlushTimeoutMs));

    public void Enqueue(LogEntry entry)
    {
        if (WireFormat.Log(entry) is { } body) _logs.Add(entry, body);
        else Count(m => m.LogsDropped++);
    }

    public void EnqueueSpan(Span span)
    {
        if (_spans == null) return;
        if (WireFormat.Span(span) is { } body) _spans.Add(span, body);
        else Count(m => m.SpansDropped++);
    }

    public Task FlushAsync(CancellationToken ct = default) => FlushAsync(once: false, ct);

    private Task FlushAsync(bool once, CancellationToken ct) => Task.WhenAll(
        _logs.FlushAsync(FlushTimeout, ct, once),
        _spans?.FlushAsync(FlushTimeout, ct, once) ?? Task.FromResult(true));

    /// <summary>At process end: one try, and more only while the server takes what it gets.</summary>
    public void FlushAtExit()
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        Task.Run(() => FlushAsync(once: true, default)).Wait(FlushTimeout);
    }

    /// <summary>Waits until nothing is being sent; for tests that move the clock.</summary>
    internal async Task Settled()
    {
        while (_logs.Busy || _spans?.Busy == true) await Task.Delay(1).ConfigureAwait(false);
    }

    private void Count(Action<ClientMetrics> change)
    {
        lock (_metricsLock) change(_metrics);
    }

    public ClientMetrics GetMetrics() { lock (_metricsLock) { return _metrics.Clone(); } }
    public void ResetMetrics() { lock (_metricsLock) { _metrics = new(); _latency.Clear(); } }
    public CircuitState CircuitBreakerState => _logs.Breaker.State;

    public void Dispose()
    {
        // Task.Run avoids deadlock when caller has a SynchronizationContext
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        await _flushTimer.DisposeAsync().ConfigureAwait(false);
        await FlushAsync().ConfigureAwait(false);
        await _logs.CloseAsync().ConfigureAwait(false);
        if (_spans != null) await _spans.CloseAsync().ConfigureAwait(false);
    }

    private sealed class Observer(BatchTransport owner, bool spans) : ISendObserver
    {
        public void Sent(int count, double latencyMs) => owner.Count(m =>
        {
            if (spans) m.SpansSent += count;
            else m.LogsSent += count;
            if (!owner._options.EnableMetrics) return;
            owner._latency.Enqueue(latencyMs);
            if (owner._latency.Count > 100) owner._latency.Dequeue();
            m.AvgLatencyMs = owner._latency.Average();
        });

        public void Dropped(int count) => owner.Count(m =>
        {
            if (spans) m.SpansDropped += count;
            else m.LogsDropped += count;
        });

        public void Failed() => owner.Count(m => m.Errors++);
        public void Retried() => owner.Count(m => m.Retries++);
        public void BreakerOpened() => owner.Count(m => m.CircuitBreakerTrips++);

        // once for the client, whether logs or spans met it
        public void KeyRefused(int status)
        {
            if (Interlocked.Exchange(ref owner._warnedAuth, 1) == 0 && owner._options.Debug)
                Console.WriteLine($"[LogTide] The API key was refused (HTTP {status}), dropping");
        }
    }
}
