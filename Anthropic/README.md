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

The returned client records `Messages` and `Beta.Messages`: plain and streaming calls, raw responses, tool runners, message threads and `AsIChatClient`.

A stream keeps the conversation and parent span of the call that made it. A tool runner and a message thread take those of the moment they run or send, so call them inside `LogTideAi.WithConversation`:

```csharp
await LogTideAi.WithConversation(ticketId, () =>
    anthropic.Beta.Messages.ToolRunner(parameters, tools).RunUntilDoneAsync());
```

Nothing is taken when `Messages` is read, so a service or a client can be kept in a field. Your client is not changed. As with `WithOptions`, the two share one `HttpClient`, so disposing one disposes it for both.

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

Added this way, a stream takes the conversation and parent span of the moment its request is sent. The handler cannot see your cancellation token there, and tells a timeout from a cancellation by how long the wait lasted: if you change `StreamIdleTimeout`, pass the same value as `streamIdleTimeout`. The same holds for the clients of the Bedrock, Vertex and Foundry packages, which `WithLogTide` records without replacing their message services.

## Retries

The recorder runs inside the client's retry loop, so each attempt is a span. Only the attempt that succeeds carries tokens, and `http.request.resend_count` is set from the second on.

## The client's own spans

The `Anthropic` client emits spans of its own to listeners of the `com.anthropic.sdk.csharp` activity source. `WithLogTide` turns them off on the client it returns, so a call is not counted twice. To keep them anyway, pass `keepClientTelemetry: true` and do not export that source to LogTide. With the handler added by hand, set `OpenTelemetry = false` as above.

## Not recorded

Message batches, token counting and the managed agents APIs.
