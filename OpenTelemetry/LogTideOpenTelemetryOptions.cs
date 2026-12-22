namespace LogTide.SDK.OpenTelemetry;

/// <summary>
/// Settings for <see cref="LogTideOpenTelemetry"/>. Provide either <see cref="Dsn"/> or
/// <see cref="ApiUrl"/> together with <see cref="ApiKey"/>, and a <see cref="ServiceName"/>.
/// </summary>
public sealed class LogTideOpenTelemetryOptions
{
    private readonly List<string> _sources = new();

    /// <summary>DSN such as <c>https://lp_key@logs.example.com</c>. Used when ApiUrl/ApiKey are not set.</summary>
    public string? Dsn { get; set; }

    /// <summary>
    /// The <c>host.name</c> of the spans. Null, the default, takes the machine's name; an empty string
    /// sends none.
    /// </summary>
    public string? Hostname { get; set; }

    /// <summary>Base URL of the LogTide API, without the <c>/v1/otlp/traces</c> path.</summary>
    public string? ApiUrl { get; set; }

    /// <summary>Project API key, sent as <c>X-API-Key</c>.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Service name, exported as the <c>service.name</c> resource attribute. Required.</summary>
    public string? ServiceName { get; set; }

    /// <summary>Exported as <c>deployment.environment</c> when set.</summary>
    public string? Environment { get; set; }

    /// <summary>Exported as <c>service.version</c> when set.</summary>
    public string? Release { get; set; }

    /// <summary>
    /// Fraction of traces kept (0.0 to 1.0), decided once at the root by trace id. Spans of a trace that
    /// started elsewhere follow the parent's decision. Default: 1.0.
    /// </summary>
    public double TracesSampleRate { get; set; } = 1.0;

    /// <summary>Instrument ASP.NET Core requests (server spans named by route). Default: true.</summary>
    public bool InstrumentAspNetCore { get; set; } = true;

    /// <summary>Instrument outgoing <c>HttpClient</c> calls (client spans, traceparent propagation). Default: true.</summary>
    public bool InstrumentHttpClient { get; set; } = true;

    /// <summary>Names of the <c>ActivitySource</c>s whose spans are exported.</summary>
    public IReadOnlyList<string> Sources => _sources;

    /// <summary>Exports the spans of an <c>ActivitySource</c> (wildcards <c>*</c> and <c>?</c> are allowed).</summary>
    public LogTideOpenTelemetryOptions AddSource(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Source name is required.", nameof(name));
        _sources.Add(name);
        return this;
    }
}
