using LogTide.SDK.Enums;

namespace LogTide.SDK.Internal;

/// <summary>
/// Circuit breaker implementation for fault tolerance.
/// </summary>
internal class CircuitBreaker
{
    private readonly int _threshold;
    private readonly int _resetTimeoutMs;
    private readonly object _lock = new();
    
    private CircuitState _state = CircuitState.Closed;
    private int _failureCount;
    private long? _lastFailure;
    private readonly TimeProvider _time;
    private bool _halfOpenProbePending;

    /// <summary>
    /// Creates a new circuit breaker.
    /// </summary>
    /// <param name="threshold">Number of failures before opening.</param>
    /// <param name="resetTimeoutMs">Time in ms before transitioning to half-open.</param>
    /// <param name="time">The clock. Default: the system's.</param>
    public CircuitBreaker(int threshold, int resetTimeoutMs, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _threshold = threshold;
        _resetTimeoutMs = resetTimeoutMs;
    }

    /// <summary>
    /// Current state of the circuit breaker.
    /// </summary>
    public CircuitState State
    {
        get
        {
            lock (_lock)
            {
                UpdateState();
                return _state;
            }
        }
    }

    /// <summary>
    /// Records a successful operation.
    /// </summary>
    public void RecordSuccess()
    {
        lock (_lock)
        {
            _failureCount = 0;
            _halfOpenProbePending = false;
            _state = CircuitState.Closed;
        }
    }

    /// <summary>
    /// Records a failed operation. Returns true when this one opened the circuit. A threshold of 0
    /// keeps it closed for ever.
    /// </summary>
    public bool RecordFailure()
    {
        lock (_lock)
        {
            UpdateState();
            _failureCount++;
            _halfOpenProbePending = false;
            _lastFailure = _time.GetTimestamp();
            if (_threshold <= 0 || _failureCount < _threshold) return false;
            var opened = _state != CircuitState.Open;
            _state = CircuitState.Open;
            return opened;
        }
    }

    /// <summary>The probe ended without telling whether the server is well.</summary>
    public void EndProbe()
    {
        lock (_lock) _halfOpenProbePending = false;
    }

    /// <summary>How long the circuit stays open; zero when it is not.</summary>
    public TimeSpan RetryIn
    {
        get
        {
            lock (_lock)
            {
                UpdateState();
                return _state == CircuitState.Open
                    ? TimeSpan.FromMilliseconds(_resetTimeoutMs) - _time.GetElapsedTime(_lastFailure!.Value)
                    : TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// Checks if an operation can be attempted.
    /// </summary>
    public bool CanAttempt()
    {
        lock (_lock)
        {
            UpdateState();
            if (_state == CircuitState.Closed) return true;
            if (_state == CircuitState.Open) return false;
            // HalfOpen: allow exactly one probe
            if (_halfOpenProbePending) return false;
            _halfOpenProbePending = true;
            return true;
        }
    }

    private void UpdateState()
    {
        if (_state == CircuitState.Open && _lastFailure.HasValue
            && _time.GetElapsedTime(_lastFailure.Value).TotalMilliseconds >= _resetTimeoutMs)
        {
            _state = CircuitState.HalfOpen;
        }
    }
}
