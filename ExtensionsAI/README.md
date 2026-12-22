# LogTide.SDK.Extensions.AI

Record the calls of any [Microsoft.Extensions.AI](https://www.nuget.org/packages/Microsoft.Extensions.AI.Abstractions) `IChatClient` in [LogTide](https://logtide.dev): conversations, tokens and errors, as spans.

```bash
dotnet add package LogTide.SDK.Extensions.AI
```

```csharp
using LogTide.SDK.Extensions.AI;
using Microsoft.Extensions.AI;

IChatClient chat = new ChatClientBuilder(myChatClient)
    .UseFunctionInvocation()
    .Use(inner => inner.WithLogTide(logtide))
    .Build();
```

Added last, as above, every request of a function invocation loop is a span. A stream keeps the conversation and parent span of the call to the recorded client; `UseFunctionInvocation` calls it only when the stream is read, so read the stream inside `LogTideAi.WithConversation`, or add the recorder first as well.

When the same request is also recorded further down, by `LogTide.SDK.OpenAI`, `LogTide.SDK.Anthropic` or a second `WithLogTide`, that record is kept and this one is dropped, so nothing is counted twice. Other calls made meanwhile, such as the ones a tool makes, are recorded next to it. A call you record by hand below the client counts as the same request only if you give it the same `InputMessages`. Do not combine it with other instrumentation such as `UseOpenTelemetry` exporting to LogTide, or each call is counted twice.

Only chat clients are recorded, not embedding generators.
