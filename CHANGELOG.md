# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.11.0] - 2026-12-21

### Added

- **Calls to language models as spans**, in `LogTide.SDK.AI`: `ILogTideClient.StartAiCall` for any provider and for tool executions, `LogTideAi.WithConversation`, `AiOptions`. Content is off by default. The core package gets no new dependency
- **`LogTide.SDK.OpenAI` package**: `LogTideOpenAIClient`, `LogTideChatClient` and `options.AddLogTide(...)` record chat completions, responses and embeddings of the official `OpenAI` client, streaming included
- **`LogTide.SDK.Anthropic` package**: `client.WithLogTide(...)` and `LogTideAnthropicHandler` record the messages of the official `Anthropic` client, with tool runners and message threads. The client's own spans are turned off on the wrapped client
- **`LogTide.SDK.Extensions.AI` package**: `chatClient.WithLogTide(...)` records any `IChatClient`, and steps aside when the request is already recorded further down
- `SpanOptions.Activate`: false starts a span that does not become the active one
- Disposing the client, or ending the process, sends the model calls still open with what they had received
- `LogTideScope.SetUser`, `SetTag`, `RemoveTag`, on logs and on the middleware's request span
- `ClientOptions.Hostname`: logs carry `hostname` and spans `host.name`, the machine's name by default
- `ClientOptions.MaxBufferBytes`, `MaxBatchBytes`, `FlushTimeoutMs`; `ClientMetrics.SpansSent`, `SpansDropped`

### Fixed

- **Logs were lost after a server outage**: the whole backlog went out in one request, and a batch met by an open circuit breaker was thrown away. Entries are now kept while the server is away and delivered in order, in requests of at most 1000 entries, one at a time. Spans follow the same rules (they were sent once and dropped on any failure)
- A `400` or `413` splits the batch, so one entry the server refuses no longer costs the others. A server that refuses everything gets one request per batch after the second
- One entry that cannot be serialised (a cycle, a value JSON has no form for) no longer costs its batch
- A process that ends without disposing the client sends what it still holds
- `BigInteger` values arrived as an object and tuples as `{}`; integers beyond 2^53 were rounded by the server
- Stack frames stay innermost first, the throwing line at the top, as in 0.10.0: an exception trimmed for size loses its outermost frames, as one with more than 100 does
- A metadata field over 10 KiB is shortened instead of sent whole
- A refused API key was warned about twice, once for logs and once for spans
- A path in the DSN or API URL was dropped from the ingestion, span and query endpoints
- `AddLogTide` with only a `Dsn` failed to build the `HttpClient`

### Changed

- **A full buffer drops the oldest entry** instead of throwing `BufferFullException` from the logging call
- Defaults: `MaxBufferSize` 20000 (was 10000), `MaxRetries` 30 (was 3), `CircuitBreakerResetMs` 10000 (was 30000)
- `FlushAsync` waits at most `FlushTimeoutMs`, and returns leaving what could not be sent in the buffer

## [0.10.0] - 2026-12-17

### Added

- **`LogTide.SDK.OpenTelemetry` package**: `LogTideOpenTelemetry.ConfigureTracing(...)`, `services.AddLogTideOpenTelemetry(...)` and `TracerProviderBuilder.AddLogTide(...)` configure the official OpenTelemetry SDK to export to `/v1/otlp/traces` with `X-API-Key`. Options: `Dsn` or `ApiUrl` + `ApiKey`, `ServiceName`, `Environment`, `Release`, `TracesSampleRate`, `AddSource`, `InstrumentAspNetCore`, `InstrumentHttpClient`. Registers the W3C propagator and a parent-based sampler (`LogTideSampler`) using the trace-id rule below. The core package gets no new dependency
- `ILogTideClient.StartSpan(string, SpanOptions)` with `Kind` (`SpanKind.Internal/Server/Client/Producer/Consumer`), `ParentSpanId`, `TraceId`, `Links`, `Attributes`, and the inbound `Sampled`/`TraceState`
- `Span.RecordException`, `Span.AddLink`, `Span.SetStatus(status, message)`, `Span.Kind`, `Span.Links`, `Span.StatusMessage`
- `ClientOptions.Environment` and `ClientOptions.Release`, exported as the `deployment.environment` and `service.version` resource attributes
- `TraceSampling.ShouldSample(traceId, rate, out traceState)`
- Logs written while an OpenTelemetry `Activity` is current carry its `trace_id` and `span_id`

### Changed

- **Spans are sent as strict OTLP/JSON**: camelCase keys (`resourceSpans`, `stringValue`), nanosecond timestamps as decimal strings, `kind`, instrumentation scope (`LogTide.SDK` and its version), attributes typed (`intValue`, `doubleValue`, `boolValue`, arrays) on spans, events and links, event attributes kept, status message. Before, LogTide stored the service as `unknown` and dropped attributes. The log wire format is unchanged
- **`TracesSampleRate` is now applied**: once per trace at the root, by trace id (`T = ceil((1 - rate) * 2^56)`, kept when the last 14 hex digits of the trace id are `>= T`). Children and requests with an inbound `traceparent` follow the parent; flag `00` means the spans are not exported (logs still flow). Kept roots with `0 < rate < 1` carry `traceState` `ot=th:<T>`; an inbound `tracestate` is exported and forwarded as is
- Server spans from `UseLogTide` are named `{METHOD} {route template}` (for example `GET /users/{id}`, path base included) and set `http.route`; without a matching route the name is just `{METHOD}`, no longer the raw path. They also set `http.method` and `http.target`
- The inbound `traceparent` span id is now the parent of the server span (it was dropped). `X-Trace-Id` is only honoured when it is a 128-bit hex id (dashes allowed), otherwise a new trace id is generated
- An exception escaping a request adds an `exception` event with `exception.type`, `exception.message` and `exception.stacktrace` (was `type`/`message`) and sets the status message and `http.status_code` 500. HTTP 5xx still ends as error. A request the client aborted (499, `http.request.aborted`) and a `BadHttpRequestException` with a 4xx status keep the event but are not errors
- The `traceparent` response header uses the server span id and the real sampled flag
- Finishing a span makes the previous span the active one again (it used to stay on the finished span). A span started inside another is its child
- A span started with no ambient `LogTideScope` opens its own scope and trace, closed when the span finishes
- `LogTideTraceparentHandler` sends the id of the active span with its sampled flag, plus `tracestate`. Without an active span it sends nothing instead of inventing a parent id that is never exported
- With the OpenTelemetry preset enabled, `UseLogTide` does not start a second server span: it uses the request `Activity` for logs, the response header and exceptions
- `Span.Finish` keeps an error status set earlier (for example by `RecordException`) instead of overwriting it with the default `Ok`
- The SDK metadata version and the span scope version come from one constant

## [0.9.4] - 2026-06-11

### Added

- `LogTideTraceparentHandler`: a `DelegatingHandler` injecting the W3C `traceparent` header on outbound `HttpClient` requests from the current `LogTideScope` (no-op without a scope or when the header is already set)

## [0.9.3] - 2026-06-11

### Added

- `ClientOptions.BeforeSend`: hook called before buffering — mutate the entry or return `null` to drop it. A throwing hook never loses the entry
- `ClientOptions.SampleRate` (0.0–1.0, default 1.0): per-entry sampling applied after `BeforeSend`

## [0.9.2] - 2026-06-11

### Changed

- **Permanent client errors (4xx except 408/429) are no longer retried**: the batch is dropped after the first attempt. `ApiException` gains `IsRetryable` and `RetryAfterMs`
- A `Retry-After` header on `429`/`503` responses now overrides the computed backoff delay

## [0.9.1] - 2026-06-11

### Added

- Every entry now carries `metadata.sdk = {"name": "logtide-dotnet", "version": ...}` (caller-provided `sdk` key wins)

## [0.9.0] - 2026-06-11

### Added

- **Microsoft.Extensions.Logging provider**: `LogTideLoggerProvider` + `ILoggingBuilder.AddLogTide(...)` (explicit client or DI-resolved). Routes `ILogger<T>` output through the client: structured state values and `BeginScope` values become metadata, levels are mapped (`Trace`/`Debug` → debug, `Critical` → critical), exceptions attach in the canonical structured format
- `LogTideClient.SerializeException(Exception)` is now public

### Changed

- **Breaking:** exceptions are now serialized under the canonical `metadata.exception` key (was `metadata.error`) using the platform's StructuredException contract: `type`, `message` (falls back to the type name), `language: "csharp"`, structured `stacktrace` frames (`function`, `file`, `line`, `column` when PDBs are available), `raw`, and a nested `cause` chain capped at depth 10. Server-side error grouping and fingerprinting now work for .NET exceptions. The Serilog sink uses the same serializer

## [0.8.3] - 2026-03-23

### Added

- **W3C traceparent** distributed tracing (replaces `X-Trace-Id`)
- **AsyncLocal `LogTideScope`** for ambient trace context across async flows
- **Span tracking** with `StartSpan`/`FinishSpan` and OpenTelemetry-compatible OTLP export
- **Breadcrumbs** — `Breadcrumb` model and ring-buffer `BreadcrumbBuffer` attached to scopes
- **Composable transport layer** — `ILogTransport`, `ISpanTransport`, `BatchTransport`, `LogTideHttpTransport`, `OtlpHttpTransport`
- **`ILogTideClient` interface** for DI and testability (with `NSubstitute`)
- **Integration system** — `IIntegration` interface, `GlobalErrorIntegration` for unhandled exceptions
- **Serilog sink** — new `LogTide.SDK.Serilog` project with `LogTideSink` and `WriteTo.LogTide()` extension
- **DSN connection string** support via `ClientOptions.FromDsn()` and `LogTideClient.FromDsn()`
- `SpanId`, `SessionId` fields on `LogEntry`
- `ServiceName`, `TracesSampleRate`, `Integrations` on `ClientOptions`
- `LogTideErrorHandlerMiddleware` for catching unhandled exceptions in ASP.NET Core
- Sensitive header filtering in middleware (`Authorization`, `Cookie`, `X-API-Key`, etc.)
- `NuGetAudit` enabled on all projects
- `FinishSpan` added to `ILogTideClient` interface

### Changed

- Target frameworks: `net8.0;net9.0` (dropped net6.0, net7.0)
- `LangVersion` updated to 13
- `LogTideClient` rewritten as thin facade over `BatchTransport` with scope enrichment
- `LogTideClient` is now `sealed` and implements `ILogTideClient`
- Middleware now uses W3C `traceparent` header (fallback to `X-Trace-Id`)
- Middleware resolved from DI (`ILogTideClient`) instead of `LogTideMiddlewareOptions.Client`
- `AddLogTide()` now registers `IHttpClientFactory` named client
- `System.Text.Json` updated to 9.0.0, `Microsoft.Extensions.Http` to 9.0.0

### Fixed

- **Circuit breaker HalfOpen** now allows exactly one probe (was allowing unlimited)
- **`DisposeAsync`** was setting `_disposed=true` before flushing, silently dropping all buffered logs
- **`Dispose()`** was not flushing buffered logs at all
- **Double-counting `LogsDropped`** when circuit breaker rejected a batch
- **`RecordFailure` called per retry attempt** instead of once — circuit breaker tripped prematurely
- **`FromDsn` HttpClient** was never disposed (resource leak)
- **`IHttpClientFactory` constructor** created 3 separate `HttpClient` instances instead of 1
- **`W3CTraceContext.Parse`** now validates hex characters, flags field, and rejects all-zeros trace/span IDs per W3C spec
- **Duplicate `X-API-Key` header** when `FromDsn` passed pre-configured HttpClient to constructor
- **Span leak in middleware** when `LogRequest` threw before `try` block — now wrapped in `try/finally`
- **Dispose race condition** — non-atomic check-then-act on `_disposed` replaced with `Interlocked.CompareExchange`
- **Sync-over-async deadlock** — `Dispose()` now uses `Task.Run` to avoid `SynchronizationContext` capture
- **`GlobalErrorIntegration._client`** visibility across threads (now `volatile`)
- Removed vulnerable `System.Net.Http 4.3.4` and `System.Text.RegularExpressions 4.3.1` from test project
- Removed vulnerable `Microsoft.AspNetCore.Http.Abstractions 2.2.0` explicit pin (uses `FrameworkReference` now)
- Removed unnecessary `System.Text.Encodings.Web` explicit pin

### Removed

- `SetTraceId()`, `GetTraceId()`, `WithTraceId()`, `WithNewTraceId()` — use `LogTideScope.Create(traceId)`
- `LogTideMiddlewareOptions.Client` property — client resolved from DI
- `LogTideMiddlewareOptions.TraceIdHeader` property — W3C `traceparent` is now the standard
- `Moq` dependency — replaced with `NSubstitute`

## [0.1.0] - 2026-01-13

### Added

- Initial release of LogTide .NET SDK
- Automatic batching with configurable size and interval
- Retry logic with exponential backoff
- Circuit breaker pattern for fault tolerance
- Max buffer size with drop policy
- Query API for searching and filtering logs
- Aggregated statistics API
- Trace ID context for distributed tracing
- Global metadata support
- Structured error serialization
- Internal metrics tracking
- Logging methods: Debug, Info, Warn, Error, Critical
- Thread-safe operations
- ASP.NET Core middleware for auto-logging HTTP requests
- Dependency injection support
- Full async/await support
- Support for .NET 6.0, 7.0, and 8.0

[0.8.3]: https://github.com/logtide-dev/logtide-sdk-csharp/compare/v0.1.0...v0.8.3
[0.1.0]: https://github.com/logtide-dev/logtide-sdk-csharp/releases/tag/v0.1.0
