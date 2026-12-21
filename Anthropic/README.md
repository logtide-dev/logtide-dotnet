# LogTide.SDK.Anthropic

Record the calls of the official [`Anthropic`](https://www.nuget.org/packages/Anthropic) client in [LogTide](https://logtide.dev): conversations, tokens and errors, as spans.

```bash
dotnet add package LogTide.SDK.Anthropic
```

```csharp
using Anthropic;
using LogTide.SDK.Anthropic;
using LogTide.SDK.Core;

await using var logtide = LogTideClient.FromDsn("https://lp_key@api.logtide.dev");
var anthropic = new AnthropicClient().WithLogTide(logtide);
```

The returned client records `Messages` and `Beta.Messages`: plain and streaming calls, raw responses, tool runners, message threads and `AsIChatClient`. Your client is not changed. As with `WithOptions`, the two share one `HttpClient`, so disposing one disposes it for both.

`WithLogTide` takes an `AiOptions` (content capture, conversation, provider name, parent scope).

## Clients with handlers

A `DelegatingHandler` can belong to one chain only, so `WithLogTide` refuses a client that already has `Handlers`. Add the recorder to them yourself:

```csharp
var anthropic = new AnthropicClient
{
    Handlers = [new LogTideAnthropicHandler(logtide), myHandler],
    OpenTelemetry = false,
};
```

Added this way, a stream or a tool runner takes the conversation and parent span of the moment its request is sent. The same holds for the clients of the Bedrock, Vertex and Foundry packages, which `WithLogTide` records without replacing their message services.

## Retries

The recorder runs inside the client's retry loop, so each attempt is a span. Only the attempt that succeeds carries tokens, and `http.request.resend_count` is set from the second on.

## The client's own spans

The `Anthropic` client emits spans of its own to listeners of the `com.anthropic.sdk.csharp` activity source. `WithLogTide` turns them off on the client it returns, so a call is not counted twice. To keep them anyway, pass `keepClientTelemetry: true` and do not export that source to LogTide. With the handler added by hand, set `OpenTelemetry = false` as above.

## Not recorded

Message batches, token counting and the managed agents APIs.
