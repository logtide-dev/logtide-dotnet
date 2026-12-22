# LogTide.SDK.OpenAI

Record the calls of the official [`OpenAI`](https://www.nuget.org/packages/OpenAI) client in [LogTide](https://logtide.dev): conversations, tokens and errors, as spans.

```bash
dotnet add package LogTide.SDK.OpenAI
```

```csharp
using System.ClientModel;
using LogTide.SDK.Core;
using LogTide.SDK.OpenAI;

await using var logtide = LogTideClient.FromDsn("https://lp_key@api.logtide.dev");
var openai = new LogTideOpenAIClient(logtide, new ApiKeyCredential(openAiKey));

var chat = openai.GetChatClient("gpt-4o");              // chat completions
var responses = openai.GetResponsesClient();            // responses (experimental in OpenAI: OPENAI001)
var embeddings = openai.GetEmbeddingClient("text-embedding-3-small");
```

`new LogTideChatClient(logtide, "gpt-4o", credential)` builds a single chat client. Both take the usual `OpenAIClientOptions` and an `AiOptions` (content capture, conversation, provider name, parent scope). Embedding input is never recorded.

For a client that is built another way, such as `AzureOpenAIClient`, add the recorder to its options:

```csharp
var options = new OpenAIClientOptions().AddLogTide(logtide);
```

Use the returned value: options that have already built a client cannot change, so a copy is returned. The two LogTide client types never change the options you pass them.

A chat stream is sent when it is first read. With `AddLogTide` alone it takes the conversation and parent span of that moment; the two LogTide client types keep those of the call that made it. The same holds for a stream of `AsIChatClient()`: to keep the context of the call, wrap the `IChatClient` with `LogTide.SDK.Extensions.AI`.

There is one span per call, retries included.

## The client's own spans

The `OpenAI` client can emit spans of its own, when the `OpenAI.Experimental.EnableOpenTelemetry` AppContext switch or `OPENAI_EXPERIMENTAL_ENABLE_OPEN_TELEMETRY=true` is set. The two LogTide client types turn them off on their own chat and responses clients, so a call is not counted twice; your other clients keep them. Pass `keepClientTelemetry: true` to keep them, and do not export the client's activity source to LogTide then. The switch cannot be changed per client through `AddLogTide`: leave it off there.

## Not recorded

The Assistants and Realtime APIs, batches, the legacy completions endpoint, audio, images, and reading back a background response.
