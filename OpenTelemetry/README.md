# LogTide.SDK.OpenTelemetry

One call that configures the official OpenTelemetry SDK to export spans to [LogTide](https://logtide.dev).

```bash
dotnet add package LogTide.SDK.OpenTelemetry
```

```csharp
using LogTide.SDK.OpenTelemetry;

builder.Services.AddLogTideOpenTelemetry(o =>
{
    o.Dsn = "https://lp_key@api.logtide.dev";   // or ApiUrl + ApiKey
    o.ServiceName = "checkout";
    o.Environment = "production";
    o.Release = "1.4.2";
    o.TracesSampleRate = 0.25;
    o.AddSource("MyApp");
});
```

Without the generic host, use `LogTideOpenTelemetry.ConfigureTracing(o => ...)` and dispose the returned provider on exit, or `tracerProviderBuilder.AddLogTide(o => ...)`.

- OTLP over HTTP to `{api url}/v1/otlp/traces` with the `X-API-Key` header
- resource: `service.name`, `service.version` (Release), `deployment.environment`
- parent-based sampler: children follow the parent, roots are kept by trace id; kept roots with `0 < rate < 1` carry `tracestate: ot=th:<T>` so LogTide can scale counts
- ASP.NET Core and `HttpClient` instrumentation on by default (`InstrumentAspNetCore`, `InstrumentHttpClient`); calls to LogTide itself are not traced
- W3C trace context and baggage propagators registered
- with `LogTide.SDK`'s `UseLogTide()` middleware, no second server span is created: logs, the `traceparent` response header and escaping exceptions use the active span

See the [main README](https://github.com/logtide-dev/logtide-sdk-csharp#opentelemetry) for details.
