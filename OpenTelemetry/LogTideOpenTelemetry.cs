using LogTide.SDK.Models;
using LogTide.SDK.Tracing;
using Microsoft.Extensions.DependencyInjection;
using global::OpenTelemetry;
using global::OpenTelemetry.Context.Propagation;
using global::OpenTelemetry.Exporter;
using global::OpenTelemetry.Resources;
using global::OpenTelemetry.Trace;

namespace LogTide.SDK.OpenTelemetry;

/// <summary>
/// OpenTelemetry tracing preset: configures the official OpenTelemetry SDK to export spans to LogTide.
/// <code>
/// using var provider = LogTideOpenTelemetry.ConfigureTracing(o =>
/// {
///     o.Dsn = "https://lp_key@logs.example.com";
///     o.ServiceName = "checkout";
///     o.Environment = "production";
///     o.AddSource("MyApp");
/// });
/// </code>
/// </summary>
public static class LogTideOpenTelemetry
{
    /// <summary>
    /// Builds and returns a <see cref="TracerProvider"/> exporting to LogTide. Dispose it on shutdown to flush.
    /// </summary>
    public static TracerProvider ConfigureTracing(Action<LogTideOpenTelemetryOptions> configure)
    {
        var options = new LogTideOpenTelemetryOptions();
        configure(options);
        return ConfigureTracing(options);
    }

    /// <inheritdoc cref="ConfigureTracing(Action{LogTideOpenTelemetryOptions})"/>
    public static TracerProvider ConfigureTracing(LogTideOpenTelemetryOptions options)
        => Sdk.CreateTracerProviderBuilder().AddLogTide(options).Build()!;

    /// <summary>
    /// Adds the LogTide exporter, resource identity, parent-based sampler and (by default) ASP.NET Core and
    /// HttpClient instrumentation to a tracer provider builder.
    /// </summary>
    public static TracerProviderBuilder AddLogTide(this TracerProviderBuilder builder,
        Action<LogTideOpenTelemetryOptions> configure)
    {
        var options = new LogTideOpenTelemetryOptions();
        configure(options);
        return builder.AddLogTide(options);
    }

    /// <inheritdoc cref="AddLogTide(TracerProviderBuilder, Action{LogTideOpenTelemetryOptions})"/>
    public static TracerProviderBuilder AddLogTide(this TracerProviderBuilder builder,
        LogTideOpenTelemetryOptions options)
    {
        var (apiUrl, apiKey) = Resolve(options);
        if (string.IsNullOrWhiteSpace(options.ServiceName))
            throw new ArgumentException("ServiceName is required.", nameof(options));
        if (double.IsNaN(options.TracesSampleRate) || options.TracesSampleRate < 0.0 || options.TracesSampleRate > 1.0)
            throw new ArgumentOutOfRangeException(nameof(options), "TracesSampleRate must be between 0.0 and 1.0");

        var resource = ResourceBuilder.CreateDefault()
            .AddService(options.ServiceName, serviceVersion: string.IsNullOrEmpty(options.Release) ? null : options.Release);
        if (!string.IsNullOrEmpty(options.Environment))
            resource.AddAttributes(new[] { new KeyValuePair<string, object>("deployment.environment", options.Environment) });
        var hostname = options.Hostname ?? System.Environment.MachineName;
        if (!string.IsNullOrEmpty(hostname))
            resource.AddAttributes(new[] { new KeyValuePair<string, object>("host.name", hostname) });

        builder.SetResourceBuilder(resource);
        builder.SetSampler(new LogTideSampler(options.TracesSampleRate));
        if (options.InstrumentAspNetCore) builder.AddAspNetCoreInstrumentation();
        if (options.InstrumentHttpClient)
        {
            // the SDK's own calls to LogTide (log ingest, queries) are not traced
            var logtideHost = new Uri(apiUrl);
            builder.AddHttpClientInstrumentation(o => o.FilterHttpRequestMessage = request =>
            {
                var uri = request.RequestUri;
                return uri == null || !uri.IsAbsoluteUri
                    || !string.Equals(uri.Authority, logtideHost.Authority, StringComparison.OrdinalIgnoreCase);
            });
        }
        if (options.Sources.Count > 0) builder.AddSource(options.Sources.ToArray());

        builder.AddOtlpExporter(o =>
        {
            o.Endpoint = TracesEndpoint(apiUrl);
            o.Protocol = OtlpExportProtocol.HttpProtobuf;
            o.Headers = "X-API-Key=" + apiKey;
        });

        Sdk.SetDefaultTextMapPropagator(new CompositeTextMapPropagator(new TextMapPropagator[]
        {
            new TraceContextPropagator(),
            new BaggagePropagator()
        }));

        // the SDK middleware defers to the active Activity, and logs correlate with it
        OpenTelemetryBridge.Enabled = true;
        builder.AddProcessor(new BridgeProcessor());
        return builder;
    }

    /// <summary>
    /// Registers the LogTide preset with the generic host's OpenTelemetry integration, which flushes on shutdown.
    /// </summary>
    public static IServiceCollection AddLogTideOpenTelemetry(this IServiceCollection services,
        Action<LogTideOpenTelemetryOptions> configure)
    {
        var options = new LogTideOpenTelemetryOptions();
        configure(options);
        services.AddOpenTelemetry().WithTracing(b => b.AddLogTide(options));
        return services;
    }

    // a path on the address is kept; the ingestion path, if given with it, is not part of it
    private static Uri TracesEndpoint(string apiUrl)
    {
        const string ingest = "/api/v1/ingest";
        var root = apiUrl.TrimEnd('/');
        if (root.EndsWith(ingest, StringComparison.OrdinalIgnoreCase)) root = root[..^ingest.Length];
        return new Uri(root + "/v1/otlp/traces");
    }

    private static (string ApiUrl, string ApiKey) Resolve(LogTideOpenTelemetryOptions options)
    {
        var apiUrl = options.ApiUrl;
        var apiKey = options.ApiKey;
        if (!string.IsNullOrEmpty(options.Dsn))
        {
            var parsed = ClientOptions.FromDsn(options.Dsn);
            if (string.IsNullOrEmpty(apiUrl)) apiUrl = parsed.ApiUrl;
            if (string.IsNullOrEmpty(apiKey)) apiKey = parsed.ApiKey;
        }
        if (string.IsNullOrEmpty(apiUrl) || string.IsNullOrEmpty(apiKey))
            throw new ArgumentException("Either Dsn or ApiUrl and ApiKey must be provided.", nameof(options));
        return (apiUrl, apiKey);
    }

    // Clears the bridge flag when the provider is disposed.
    private sealed class BridgeProcessor : BaseProcessor<System.Diagnostics.Activity>
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) OpenTelemetryBridge.Enabled = false;
            base.Dispose(disposing);
        }
    }
}
