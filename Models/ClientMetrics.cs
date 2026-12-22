namespace LogTide.SDK.Models;

/// <summary>
/// Internal SDK metrics for monitoring.
/// </summary>
public class ClientMetrics
{
    /// <summary>
    /// Total logs successfully sent.
    /// </summary>
    public long LogsSent { get; set; }

    /// <summary>
    /// Logs lost for any reason: buffer full, refused, retries used up, left at close or captured after it.
    /// </summary>
    public long LogsDropped { get; set; }

    /// <summary>
    /// Total spans successfully sent.
    /// </summary>
    public long SpansSent { get; set; }

    /// <summary>
    /// Spans lost, for the same reasons as logs.
    /// </summary>
    public long SpansDropped { get; set; }

    /// <summary>
    /// Total number of send errors.
    /// </summary>
    public long Errors { get; set; }

    /// <summary>
    /// Total number of retry attempts.
    /// </summary>
    public long Retries { get; set; }

    /// <summary>
    /// Average send latency in milliseconds.
    /// </summary>
    public double AvgLatencyMs { get; set; }

    /// <summary>
    /// Number of times the circuit breaker has tripped.
    /// </summary>
    public long CircuitBreakerTrips { get; set; }

    /// <summary>
    /// Creates a copy of the metrics.
    /// </summary>
    public ClientMetrics Clone() => new()
    {
        LogsSent = LogsSent,
        LogsDropped = LogsDropped,
        SpansSent = SpansSent,
        SpansDropped = SpansDropped,
        Errors = Errors,
        Retries = Retries,
        AvgLatencyMs = AvgLatencyMs,
        CircuitBreakerTrips = CircuitBreakerTrips
    };
}
