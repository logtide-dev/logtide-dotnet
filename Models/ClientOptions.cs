using LogTide.SDK.Integrations;

namespace LogTide.SDK.Models;

/// <summary>
/// Configuration options for LogTideClient.
/// </summary>
public class ClientOptions
{
    /// <summary>
    /// Base URL of the LogTide API (e.g., "https://logtide.dev" or "http://localhost:8080").
    /// </summary>
    public string ApiUrl { get; set; } = string.Empty;

    /// <summary>
    /// Project API key (starts with "lp_").
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// DSN string that encodes both API URL and API key (e.g., "https://lp_mykey@api.logtide.dev").
    /// </summary>
    public string? Dsn { get; set; }

    /// <summary>
    /// Service name for tracing. Default: "app".
    /// </summary>
    public string ServiceName { get; set; } = "app";

    /// <summary>
    /// The host name sent with logs (<c>hostname</c>) and spans (<c>host.name</c>). Null, the default,
    /// takes the machine's name; an empty string sends none.
    /// </summary>
    public string? Hostname { get; set; }

    internal string HostnameOrDefault
    {
        get
        {
            if (Hostname != null) return Hostname;
            try { return System.Environment.MachineName; }
            catch (InvalidOperationException) { return ""; }
        }
    }

    /// <summary>
    /// Sample rate for traces (0.0 to 1.0), applied once per trace at its root. Children and requests
    /// carrying a traceparent follow the parent decision. Default: 1.0.
    /// </summary>
    public double TracesSampleRate { get; set; } = 1.0;

    /// <summary>
    /// Deployment environment, exported as the <c>deployment.environment</c> resource attribute on spans.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Service release or version, exported as the <c>service.version</c> resource attribute on spans.
    /// </summary>
    public string? Release { get; set; }

    /// <summary>
    /// Integrations to register on client initialization.
    /// </summary>
    public List<IIntegration> Integrations { get; set; } = [];

    /// <summary>
    /// Number of logs to batch before sending. Default: 100.
    /// </summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// Interval in milliseconds to auto-flush logs. Default: 5000ms.
    /// </summary>
    public int FlushIntervalMs { get; set; } = 5000;

    /// <summary>
    /// Most logs, and most spans, kept while they cannot be sent; past it the oldest are dropped.
    /// Default: 20000.
    /// </summary>
    public int MaxBufferSize { get; set; } = 20000;

    /// <summary>
    /// The same limit in bytes of serialised entries. Default: 16 MiB.
    /// </summary>
    public int MaxBufferBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>
    /// Most bytes in one request. Default: 5 MiB.
    /// </summary>
    public int MaxBatchBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>
    /// How long a flush, and so a dispose or the end of the process, waits at most. Default: 10000ms.
    /// </summary>
    public int FlushTimeoutMs { get; set; } = 10000;

    /// <summary>
    /// Times a batch is sent again after a failure before it is dropped. Default: 30, about five
    /// minutes of outage.
    /// </summary>
    public int MaxRetries { get; set; } = 30;

    /// <summary>
    /// Initial retry delay in milliseconds (uses exponential backoff). Default: 1000ms.
    /// </summary>
    public int RetryDelayMs { get; set; } = 1000;

    /// <summary>
    /// Number of consecutive failures before opening circuit breaker. Default: 5.
    /// </summary>
    public int CircuitBreakerThreshold { get; set; } = 5;

    /// <summary>
    /// Time in milliseconds before retrying after circuit opens. Default: 10000ms.
    /// </summary>
    public int CircuitBreakerResetMs { get; set; } = 10000;

    /// <summary>
    /// Whether to track internal metrics. Default: true.
    /// </summary>
    public bool EnableMetrics { get; set; } = true;

    /// <summary>
    /// Enable debug logging to console. Default: false.
    /// </summary>
    public bool Debug { get; set; } = false;

    /// <summary>
    /// Global metadata added to all logs.
    /// </summary>
    public Dictionary<string, object?> GlobalMetadata { get; set; } = new();

    /// <summary>
    /// Hook called before buffering: mutate the entry or return null to drop it.
    /// A throwing hook never loses the entry.
    /// </summary>
    public Func<LogEntry, LogEntry?>? BeforeSend { get; set; }

    /// <summary>
    /// Per-entry sampling rate in [0.0, 1.0], applied after BeforeSend. Default 1.0.
    /// </summary>
    public double SampleRate { get; set; } = 1.0;

    /// <summary>
    /// Automatically generate trace IDs for logs that don't have one. Default: false.
    /// </summary>
    public bool AutoTraceId { get; set; } = false;

    /// <summary>
    /// HTTP timeout in seconds. Default: 30.
    /// </summary>
    public int HttpTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Creates ClientOptions from a DSN string.
    /// </summary>
    public static ClientOptions FromDsn(string dsn)
    {
        var uri = new Uri(dsn);
        return new ClientOptions
        {
            // a path is the prefix of an instance behind a reverse proxy
            ApiUrl = $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}{uri.AbsolutePath.TrimEnd('/')}",
            ApiKey = uri.UserInfo
        };
    }

    /// <summary>
    /// Resolves DSN into ApiUrl and ApiKey if they are not already set.
    /// </summary>
    internal void Resolve()
    {
        if (string.IsNullOrEmpty(Dsn)) return;
        var parsed = FromDsn(Dsn);
        if (string.IsNullOrEmpty(ApiUrl)) ApiUrl = parsed.ApiUrl;
        if (string.IsNullOrEmpty(ApiKey)) ApiKey = parsed.ApiKey;
    }
}
