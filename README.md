<p align="center">
  <img src="https://raw.githubusercontent.com/logtide-dev/logtide/main/docs/images/logo.png" alt="LogTide Logo" width="400">
</p>

<h1 align="center">LogTide .NET SDK</h1>

<p align="center">
  <a href="https://www.nuget.org/packages/LogTide.SDK"><img src="https://img.shields.io/nuget/v/LogTide.SDK?color=blue" alt="NuGet"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License"></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-8.0+-purple.svg" alt=".NET"></a>
  <a href="https://github.com/logtide-dev/logtide-sdk-csharp/releases"><img src="https://img.shields.io/github/v/release/logtide-dev/logtide-sdk-csharp" alt="Release"></a>
</p>

<p align="center">
  Official .NET SDK for <a href="https://logtide.dev">LogTide</a> with automatic batching, retry logic, circuit breaker, W3C distributed tracing, span tracking, breadcrumbs, and ASP.NET Core middleware support.
</p>

---

## Features

- **Automatic batching** with configurable size and interval
- **Retry logic** with exponential backoff
- **Circuit breaker** pattern for fault tolerance
- **W3C traceparent** distributed tracing
- **Span tracking** with strict OTLP/JSON export
- **OpenTelemetry preset** (`LogTide.SDK.OpenTelemetry`)
- **AI calls** as spans: conversations, tokens and errors (`LogTide.SDK.OpenAI`, `LogTide.SDK.Anthropic`, `LogTide.SDK.Extensions.AI`)
- **AsyncLocal scope** for ambient trace context
- **Breadcrumbs** for event tracking within a scope
- **Composable transport layer** (LogTide HTTP, OTLP)
- **Integration system** (global error handler, extensible)
- **Serilog sink** (`LogTide.SDK.Serilog`)
- **DSN connection string** support
- **ASP.NET Core middleware** with sensitive header filtering
- **Query API** for searching and filtering logs
- **Dependency injection** with `IHttpClientFactory`
- **Full async/await support**
- **Thread-safe**

## Requirements

- .NET 8.0 or .NET 9.0

## Installation

```bash
dotnet add package LogTide.SDK
```

For the OpenTelemetry preset:

```bash
dotnet add package LogTide.SDK.OpenTelemetry
```

For Serilog integration:

```bash
dotnet add package LogTide.SDK.Serilog
```

To record calls to language models, add the package of the client you use:

```bash
dotnet add package LogTide.SDK.OpenAI
dotnet add package LogTide.SDK.Anthropic
dotnet add package LogTide.SDK.Extensions.AI
```

## Quick Start

```csharp
using LogTide.SDK.Core;
using LogTide.SDK.Models;

// Create client with DSN
await using var client = LogTideClient.FromDsn("https://lp_your_key@api.logtide.dev");

// Send logs
client.Info("api-gateway", "Server started", new() { ["port"] = 3000 });
client.Error("database", "Connection failed", new Exception("Timeout"));

// Use scoped tracing
using (var scope = LogTideScope.Create())
{
    client.Info("api", "Request received");   // automatically gets W3C trace ID
    client.Info("db", "Query executed");       // same trace ID
}
```

---

## ASP.NET Core Integration

```csharp
using LogTide.SDK.Core;
using LogTide.SDK.Middleware;
using LogTide.SDK.Models;

var builder = WebApplication.CreateBuilder(args);

// Register LogTide with IHttpClientFactory
builder.Services.AddLogTide(new ClientOptions
{
    ApiUrl = builder.Configuration["LogTide:ApiUrl"]!,
    ApiKey = builder.Configuration["LogTide:ApiKey"]!,
    ServiceName = "my-api",
    GlobalMetadata = new() { ["env"] = builder.Environment.EnvironmentName }
});

var app = builder.Build();

// Catch unhandled exceptions
app.UseLogTideErrors();

// Auto-log HTTP requests with W3C traceparent support
app.UseLogTide(o => o.ServiceName = "my-api");

app.MapGet("/", (ILogTideClient logger) =>
{
    logger.Info("my-api", "Hello!");
    return Results.Ok();
});

app.Run();
```

The middleware automatically:
- Parses incoming `traceparent` headers (W3C standard)
- Creates a `LogTideScope` per request
- Starts a server span per request, named `{METHOD} {route template}` (just `{METHOD}` when no route matched), and finishes it when the request ends. A valid inbound `traceparent` becomes its parent and its sampled flag is honoured
- Records an escaping exception as an `exception` event and sets the span status to error; HTTP 5xx is an error
- Emits a `traceparent` response header with the server span id and the real sampled flag
- Filters sensitive headers (`Authorization`, `Cookie`, etc.)

---

## Span Tracking

```csharp
using var scope = LogTideScope.Create();

var span = client.StartSpan("process-order");
span.SetAttribute("order.id", "ORD-123");

// ... do work ...

span.AddEvent("validation-complete", new() { ["items"] = 3 });
client.FinishSpan(span, SpanStatus.Ok);
```

Pick the kind, add links and attributes at start, and record exceptions:

```csharp
var span = client.StartSpan("orders.publish", new SpanOptions
{
    Kind = SpanKind.Producer,                       // Internal (default), Server, Client, Producer, Consumer
    Attributes = new() { ["queue"] = "orders" },
    Links = new() { new SpanLink(otherTraceId, otherSpanId) }
});
try { /* ... */ }
catch (Exception ex) { span.RecordException(ex); throw; }   // exception event + status error
finally { client.FinishSpan(span); }
```

- A span started inside another becomes its child; finishing it makes the parent the active span again.
- Without an ambient `LogTideScope` (queue jobs, commands) a span opens its own trace and nested spans join it. The scope closes when the span finishes, so call `FinishSpan` for every span you start.
- `TracesSampleRate` is applied once, at the root of a trace, from the trace id. Child spans and requests that arrive with a `traceparent` follow the sampled flag they carry. When `0 < rate < 1` the exported spans carry `traceState: "ot=th:<T>"` so LogTide can scale counts. Logs are not affected by span sampling.
- Spans are exported as OTLP/JSON to `/v1/otlp/traces`. `ClientOptions.Environment` and `ClientOptions.Release` become the `deployment.environment` and `service.version` resource attributes.
- Outgoing calls: add `LogTideTraceparentHandler` to your `HttpClient` to send `traceparent` (and `tracestate`) for the active span. Without an active span nothing is sent.
- Logs written inside a span carry its `trace_id` and `span_id`, also when the active span is an OpenTelemetry `Activity`.

---

## OpenTelemetry

If you already use (or prefer) the official OpenTelemetry SDK, the `LogTide.SDK.OpenTelemetry` package configures it to export to LogTide. The core package does not depend on OpenTelemetry.

```bash
dotnet add package LogTide.SDK.OpenTelemetry
```

```csharp
using LogTide.SDK.OpenTelemetry;

// generic host (flushes on shutdown)
builder.Services.AddLogTideOpenTelemetry(o =>
{
    o.Dsn = "https://lp_key@api.logtide.dev";   // or ApiUrl + ApiKey
    o.ServiceName = "checkout";
    o.Environment = "production";
    o.Release = "1.4.2";
    o.TracesSampleRate = 0.25;
    o.AddSource("MyApp");                        // your ActivitySources
});

// or standalone: dispose the provider on exit to flush
using var provider = LogTideOpenTelemetry.ConfigureTracing(o => { /* same options */ });
```

The preset exports OTLP over HTTP to `/v1/otlp/traces` with `X-API-Key`, registers the W3C trace context propagator, instruments ASP.NET Core and `HttpClient` (turn off with `InstrumentAspNetCore` / `InstrumentHttpClient`), and uses a parent-based sampler with the same trace-id rule as the core SDK. With it on, `UseLogTide()` does not start a second server span: it uses the request's active span, and logs, the `traceparent` response header and escaping exceptions use that span. You can also call `AddLogTide(...)` on a `TracerProviderBuilder` you manage yourself.

---

## AI Calls

Calls to language models are recorded as spans, so LogTide shows them as conversations with tokens and errors. The core package depends on no AI client: each client has its own package.

```csharp
using System.ClientModel;
using Anthropic;
using LogTide.SDK.AI;
using LogTide.SDK.Anthropic;
using LogTide.SDK.OpenAI;

var openai = new LogTideOpenAIClient(logtide, new ApiKeyCredential(openAiKey));
var chat = openai.GetChatClient("gpt-4o");

var anthropic = new AnthropicClient().WithLogTide(logtide);

await LogTideAi.WithConversation(ticketId, async () =>
{
    await foreach (var update in chat.CompleteChatStreamingAsync(question))
        Console.Write(update.ContentUpdate.Count > 0 ? update.ContentUpdate[0].Text : "");
});
```

The wrapped client returns the same results, errors and streams. With a null LogTide client it records nothing. A client's own spans are turned off on the wrapped copy, so a call is not counted twice (`keepClientTelemetry: true` keeps them).

| Client | How | Recorded |
|--------|-----|----------|
| [OpenAI](OpenAI/README.md) | `LogTideOpenAIClient`, `LogTideChatClient`, or `options.AddLogTide(logtide)` | chat completions, responses, embeddings |
| [Anthropic](Anthropic/README.md) | `client.WithLogTide(logtide)` | messages and beta messages, tool runners, message threads |
| [Microsoft.Extensions.AI](ExtensionsAI/README.md) | `chatClient.WithLogTide(logtide)` | any `IChatClient` |

### Content and options

```csharp
var ai = new AiOptions
{
    CaptureContent = false,   // default: no prompts, answers, tool data or error messages
    ConversationId = "abc",   // for every call of this client; WithConversation wins over it
    Provider = "groq",        // for OpenAI or Anthropic compatible providers
    Scope = null,             // make the calls children of this scope's span
};
```

With content off, a failed call records the error type and the HTTP status, never the provider's message, which can quote the prompt. With `CaptureContent = true` messages and system instructions are recorded in the OpenTelemetry GenAI shape. Images, audio and documents are replaced by their type and size and links to them are left out, also inside tool results. Each attribute is kept under 10 240 characters: the oldest messages are dropped first, then long strings are shortened.

`gen_ai.usage.input_tokens` is always all input tokens, cached ones included, also for Anthropic, which counts them apart. Values the provider does not send are left out.

A call is a child of the active span: a `LogTideScope` span or a recorded `Activity`. Otherwise it starts its own trace. A stream sends its request later, and keeps the conversation and parent span of the call that made it. An abandoned or cancelled stream is not an error. A call still open when the LogTide client is disposed, or when the process ends, is sent with what it had received. Past 1000 open calls the oldest is dropped. Embedding input is never recorded, not even through an error message.

### Other providers and tools

```csharp
using var call = logtide.StartAiCall(new AiCallInfo { Provider = "mistral", Model = "mistral-large-latest" });
try
{
    var answer = await AskMistral(question);
    call.RecordResponse(new AiResponse { Model = answer.Model, Id = answer.Id, FinishReasons = ["stop"] });
    call.RecordUsage(new AiUsage { InputTokens = answer.PromptTokens, OutputTokens = answer.CompletionTokens });
}
catch (Exception e)
{
    call.RecordError(e);
    throw;
}

// a tool your code runs for the model
using var tool = logtide.StartAiCall(new AiCallInfo { Operation = "execute_tool", ToolName = "get_order", ToolArguments = args });
tool.RecordResponse(new AiResponse { ToolResult = await GetOrder(args) });
```

`InputTokens` must include cached tokens. Tool arguments and results are recorded only with `CaptureContent = true`.

---

## User and Tags

```csharp
using var scope = LogTideScope.Create();       // the middleware makes one per request
scope.SetUser("u-123", username: "alice");     // LogTideScope.Current?.SetUser(...) inside a request
scope.SetTag("tenant", "acme");

client.Info("api", "Order placed");            // metadata.user and metadata.tags
scope.RemoveTag("tenant");
scope.SetUser(null);                           // clears the user
```

Each log takes a copy when it is written. A scope created inside another starts with its user and tags and changes only its own. A `user` in the entry's own metadata wins over the scope's; a scope tag wins over an entry tag with the same name. The middleware also puts them on the request span (`enduser.id`, `user.email`, `user.name`, one attribute per tag). Nothing about the user is collected unless you set it.

Integers beyond 2^53 and `BigInteger` values are sent as strings, tuples as arrays. A metadata field over 10 KiB is shortened and the entry marked `_truncated`.

---

## Breadcrumbs

```csharp
using var scope = LogTideScope.Create();

client.AddBreadcrumb(new Breadcrumb { Message = "User clicked button", Type = "ui" });
client.AddBreadcrumb(new Breadcrumb { Message = "API call started", Type = "http" });

// Breadcrumbs are automatically attached to logs within this scope
client.Error("app", "Something failed");
```

---

## Serilog Integration

```csharp
using LogTide.SDK.Serilog;

await using var logtideClient = LogTideClient.FromDsn("https://lp_key@api.logtide.dev");

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.LogTide(logtideClient, serviceName: "my-service")
    .CreateLogger();

Log.Information("User {UserId} logged in", 42);  // forwarded to LogTide
```

### Alternative: Serilog.Sinks.OpenTelemetry

If you prefer to use the community [`Serilog.Sinks.OpenTelemetry`](https://github.com/serilog/serilog-sinks-opentelemetry) package directly, for example to share a single sink configuration for logs and traces, point it at LogTide's OTLP endpoints:

```csharp
using Serilog;
using Serilog.Sinks.OpenTelemetry;

Log.Logger = new LoggerConfiguration()
    .WriteTo.OpenTelemetry(options =>
    {
        options.LogsEndpoint   = "https://your-logtide-host/v1/otlp/logs";
        options.TracesEndpoint = "https://your-logtide-host/v1/otlp/traces";
        options.Protocol = OtlpProtocol.HttpProtobuf;
        options.Headers = new Dictionary<string, string>
        {
            ["X-API-Key"] = "lp_your_key"
        };
    })
    .CreateLogger();
```

> **Important:** always set `LogsEndpoint` and `TracesEndpoint` to the **full URL including the path**. Setting only `options.Endpoint = "https://your-logtide-host"` causes `Serilog.Sinks.OpenTelemetry` to auto-append `/v1/logs` and `/v1/traces`, which do **not** match LogTide's OTLP routes (`/v1/otlp/logs` and `/v1/otlp/traces`). If you set `Endpoint` to the full OTLP path, the sink will append the suffix again and produce a broken URL like `.../v1/otlp/logs/v1/logs`.

---

## Configuration Options

| Option | Type | Default | Description |
|--------|------|---------|-------------|
| `ApiUrl` | `string` | **required** | Base URL of your LogTide instance |
| `ApiKey` | `string` | **required** | Project API key (starts with `lp_`) |
| `Dsn` | `string?` | `null` | DSN string (alternative to ApiUrl + ApiKey) |
| `ServiceName` | `string` | `"app"` | Service name for tracing |
| `BatchSize` | `int` | `100` | Logs to batch before sending |
| `FlushIntervalMs` | `int` | `5000` | Auto-flush interval in ms |
| `MaxBufferSize` | `int` | `20000` | Most logs, and most spans, kept while they cannot be sent |
| `MaxBufferBytes` | `int` | `16 MiB` | The same limit in bytes |
| `MaxBatchBytes` | `int` | `5 MiB` | Most bytes in one request |
| `MaxRetries` | `int` | `30` | Times a batch is sent again before it is dropped |
| `RetryDelayMs` | `int` | `1000` | Initial retry delay (doubles up to 10 s) |
| `CircuitBreakerThreshold` | `int` | `5` | Failures before opening circuit, `0` disables it |
| `CircuitBreakerResetMs` | `int` | `10000` | Time before retrying after circuit opens |
| `FlushTimeoutMs` | `int` | `10000` | Longest wait of a flush, a dispose and the end of the process |
| `HttpTimeoutSeconds` | `int` | `30` | Timeout of one request |
| `TracesSampleRate` | `double` | `1.0` | Fraction of traces kept, decided once at the root |
| `Environment` | `string?` | `null` | `deployment.environment` on spans |
| `Release` | `string?` | `null` | `service.version` on spans |
| `Hostname` | `string?` | machine name | `hostname` on logs, `host.name` on spans; `""` sends none |
| `Integrations` | `List<IIntegration>` | `[]` | Integrations to register |
| `GlobalMetadata` | `Dictionary` | `{}` | Metadata added to all logs |
| `Debug` | `bool` | `false` | Enable debug logging to console |

---

## Delivery

Logs and spans are buffered apart and sent oldest first, one request at a time, at most 1000 entries each. While the server cannot be reached (network errors, timeouts, `408`, `429`, `5xx`) they are kept and sent again, honouring `Retry-After`; an open circuit breaker only pauses sending. A `400` or `413` splits the batch so that only the refused entry is lost; when two batches in a row are refused to the last entry, the next ones are sent once and dropped whole until the server accepts one. Other `4xx` answers drop the batch. When the buffer is full the oldest entries are dropped: logging never throws and never blocks. `GetMetrics()` counts what was sent and dropped.

Dispose the client to send what is left (the host does it for a client registered with `AddLogTide`). If the process ends without it, the SDK tries once more, waiting at most `FlushTimeoutMs`. Nothing is sent after a crash or a kill.

A path in the DSN or API URL is kept as the prefix of every endpoint.

---

## Breaking Changes (v0.8.3)

- `SetTraceId()`, `GetTraceId()`, `WithTraceId()`, `WithNewTraceId()` removed — use `LogTideScope.Create(traceId)`
- `LogTideMiddlewareOptions.Client` removed — client resolved from DI
- Default trace header: `X-Trace-Id` replaced by W3C `traceparent`
- Target frameworks: `net8.0;net9.0` (dropped net6/net7)
- `LogTideClient` is now `sealed`, implements `ILogTideClient`
- `LogEntry` has new optional fields `SpanId`, `SessionId`

---

## Examples

See the [examples/](./examples) directory for complete working examples.

## Contributing

Contributions are welcome! Please see [CONTRIBUTING.md](CONTRIBUTING.md) for guidelines.

## License

MIT License - see [LICENSE](LICENSE) for details.

## Links

- [LogTide Website](https://logtide.dev)
- [Documentation](https://logtide.dev/docs/sdks/dotnet/)
- [GitHub Issues](https://github.com/logtide-dev/logtide-sdk-csharp/issues)
