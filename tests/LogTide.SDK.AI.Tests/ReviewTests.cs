using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Helpers.Beta;
using Anthropic.Models.Beta.Messages;
using LogTide.SDK.Anthropic;
using LogTide.SDK.Core;
using LogTide.SDK.Extensions.AI;
using LogTide.SDK.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using Plain = Anthropic.Models.Messages;

namespace LogTide.SDK.AI.Tests;

public sealed class ReviewTests : IAsyncLifetime
{
    private FakeServer _server = null!;
    public async Task InitializeAsync() => _server = await FakeServer.Start();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private const string Completion =
        """{"id":"c1","object":"chat.completion","created":1,"model":"m2","choices":[{"index":0,"message":{"role":"assistant","content":"hello"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";
    private const string ToolCall =
        """{"id":"c0","object":"chat.completion","created":1,"model":"m2","choices":[{"index":0,"message":{"role":"assistant","content":null,"tool_calls":[{"id":"t1","type":"function","function":{"name":"lookup","arguments":"{}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""";
    private const string Embedding =
        """{"object":"list","data":[{"object":"embedding","index":0,"embedding":"AACAPw=="}],"model":"e2","usage":{"prompt_tokens":3,"total_tokens":3}}""";
    private const string Chunk =
        "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"m2\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"a\"},\"finish_reason\":null}]}\n\n";
    private const string Message =
        """{"id":"m1","type":"message","role":"assistant","model":"claude2","content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn","stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}""";
    private const string MessageStart =
        "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude2\",\"content\":[],\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}\n\n";

    private OpenAIClientOptions Options() => new()
    {
        Endpoint = new Uri(_server.Url + "/v1"),
        RetryPolicy = new ClientRetryPolicy(0),
    };

    private static readonly ApiKeyCredential Key = new("sk");

    private LogTideChatClient Chat(AiOptions? ai = null) => new(_server.LogTide, "m", Key, Options(), ai);

    private IAnthropicClient Anthropic() =>
        new AnthropicClient(new ClientOptions { ApiKey = "sk", BaseUrl = _server.Url, MaxRetries = 0 }).WithLogTide(_server.LogTide);

    private static MessageCreateParams BetaAsk() =>
        new() { Model = "c", MaxTokens = 5, Messages = [new BetaUserMessageParam { Content = "x" }] };

    private static Plain.MessageCreateParams Ask() =>
        new() { Model = "c", MaxTokens = 5, Messages = [new Plain.UserMessageParam { Content = "x" }] };

    private static async Task<int> Count<T>(IAsyncEnumerable<T> source)
    {
        var count = 0;
        await foreach (var _ in source) count++;
        return count;
    }

    // 1: an inner record covers an outer one only for the same request

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACallMadeByAToolDoesNotReplaceTheChat(bool sameQuestion, bool fails)
    {
        var chats = 0;
        _server.Handler = r => r.Path.EndsWith("embeddings") ? Reply.Json(Embedding)
            : r.Body.Contains("sub-question") ? Reply.Json(Completion)
            : ++chats == 1 ? Reply.Json(ToolCall)
            // with the same question the tool's own chat request is the second one
            : sameQuestion && chats == 2 ? Reply.Json(Completion)
            : fails ? Reply.Json("""{"error":{"message":"boom"}}""", 400) : Reply.Json(Completion);
        var sub = Chat();
        var embeddings = new LogTideOpenAIClient(_server.LogTide, Key, Options()).GetEmbeddingClient("e");
        var tool = AIFunctionFactory.Create(async () =>
        {
            await embeddings.GenerateEmbeddingAsync("q");
            await sub.CompleteChatAsync(sameQuestion ? "hi" : "sub-question");
            return "doc";
        }, "lookup");
        var chat = new ChatClient("m", Key, Options()).AsIChatClient()
            .AsBuilder().UseFunctionInvocation().Build().WithLogTide(_server.LogTide, new AiOptions { Provider = "outer" });

        var error = await Record.ExceptionAsync(() => chat.GetResponseAsync("hi", new ChatOptions { Tools = [tool] }));

        Assert.Equal(fails, error != null);
        var spans = await _server.Spans();
        var outer = Assert.Single(spans, s => Equals(s["gen_ai.provider.name"], "outer"));
        Assert.Equal(fails ? 2 : 1, outer.Status);
        Assert.Equal(3, spans.Count);
    }

    [Fact] // a tool recorded by hand, in a loop of the application's own
    public async Task ACallInsideARecordedToolDoesNotReplaceTheChat()
    {
        _server.Handler = _ => Reply.Json(Completion);
        var sub = Chat();
        var own = new OwnLoop(async () =>
        {
            using var tool = _server.LogTide.StartAiCall(new AiCallInfo { Operation = "execute_tool", ToolName = "t" });
            await sub.CompleteChatAsync("hi");
        });
        await own.WithLogTide(_server.LogTide, new AiOptions { Provider = "outer" }).GetResponseAsync("hi");
        var spans = await _server.Spans();
        Assert.Single(spans, s => Equals(s["gen_ai.provider.name"], "outer"));
        Assert.Equal(3, spans.Count);
    }

    private sealed class OwnLoop(Func<Task> work) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await work();
            return new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "done"));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(System.Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    // 2: the caller's options are not changed

    [Fact]
    public async Task OneOptionsObjectServesSeveralClients()
    {
        _server.Handler = _ => Reply.Json(Completion);
        var options = Options();
        var first = new LogTideChatClient(_server.LogTide, "m", Key, options);
        var second = new LogTideChatClient(_server.LogTide, "m2", Key, options);
        var third = new LogTideOpenAIClient(_server.LogTide, Key, options).GetChatClient("m3");
        await new ChatClient("plain", Key, options).CompleteChatAsync("hi");
        Assert.Empty(await _server.Spans());
        await first.CompleteChatAsync("hi");
        await second.CompleteChatAsync("hi");
        await third.CompleteChatAsync("hi");
        Assert.Equal(["chat m", "chat m2", "chat m3"], (await _server.Spans()).Select(s => s.Name));
    }

    [Fact]
    public async Task UsedOptionsAreCopiedNotChanged()
    {
        _server.Handler = _ => Reply.Json(Completion);
        var options = Options();
        var plain = new ChatClient("plain", Key, options);
        var recorded = new LogTideChatClient(_server.LogTide, "m", Key, options);
        var added = options.AddLogTide(_server.LogTide);
        Assert.NotSame(options, added);
        await plain.CompleteChatAsync("hi");
        Assert.Empty(await _server.Spans());
        await recorded.CompleteChatAsync("hi");
        await new ChatClient("added", Key, added).CompleteChatAsync("hi");
        Assert.Equal(["chat m", "chat added"], (await _server.Spans()).Select(s => s.Name));
    }

    // 3, A17: nothing kept by the application carries an old context

    [Fact]
    public async Task AKeptServiceCarriesNothingIntoLaterCalls()
    {
        _server.Handler = r => r.Body.Contains("\"stream\":true") ? Reply.Events(MessageStart) : Reply.Json(Message);
        var client = Anthropic();
        global::Anthropic.Services.Beta.IMessageService beta = null!;
        global::Anthropic.Services.IMessageService plain = null!;
        IAnthropicClient options = null!;
        Tracing.Span old;
        using (LogTideScope.Create())
        {
            old = _server.LogTide.StartSpan("first request");
            LogTideAi.WithConversation("first", () =>
            {
                beta = client.Beta.Messages;
                plain = client.Messages;
                options = client.WithOptions(o => o);
            });
            _server.LogTide.FinishSpan(old);
        }

        await Task.Run(async () =>
        {
            await beta.Create(BetaAsk());
            await plain.Create(Ask());
            await Count(beta.CreateStreaming(BetaAsk()));
            await beta.ToolRunner(BetaAsk(), []).RunUntilDoneAsync();
            var thread = beta.Thread(new ThreadCreateParams
            {
                Model = "c", MaxTokens = 5, Messages = [new BetaUserMessageParam { Content = "x" }],
            });
            await thread.Send();
            await options.Messages.Create(Ask());
            await LogTideAi.WithConversation("second", () => beta.ToolRunner(BetaAsk(), []).RunUntilDoneAsync());
        });

        var spans = (await _server.Spans()).Where(s => s.Name.StartsWith("chat")).ToList();
        Assert.Equal(7, spans.Count);
        Assert.All(spans, s => Assert.NotEqual(old.TraceId, s.TraceId));
        Assert.Equal(new object?[] { null, null, null, null, null, null, "second" }, spans.Select(s => s["gen_ai.conversation.id"]));
    }

    [Fact] // a stream object read a second time takes the context of that moment
    public async Task AStreamReadAgainDoesNotKeepItsFirstContext()
    {
        _server.Handler = _ => Reply.Events(Chunk, "data: [DONE]\n\n");
        var stream = LogTideAi.WithConversation("first", () => Chat().CompleteChatStreamingAsync("hi"));
        await Count(stream);
        await LogTideAi.WithConversation("second", () => Count(stream));
        Assert.Equal(["first", "second"], (await _server.Spans()).Select(s => (string)s["gen_ai.conversation.id"]!));
    }

    [Fact] // an empty context is a context: the stream does not take that of whoever reads it
    public async Task AStreamMadeWithNoContextTakesNoneFromItsReader()
    {
        _server.Handler = _ => Reply.Events(Chunk, "data: [DONE]\n\n");
        var stream = Chat().CompleteChatStreamingAsync("hi");
        Tracing.Span reader;
        using (LogTideScope.Create())
        {
            reader = _server.LogTide.StartSpan("reader");
            await LogTideAi.WithConversation("reader", () => Count(stream));
            _server.LogTide.FinishSpan(reader);
        }
        var span = (await _server.Spans()).Single(s => s.Name == "chat m");
        Assert.Null(span["gen_ai.conversation.id"]);
        Assert.Null(span.ParentSpanId);
        Assert.NotEqual(reader.TraceId, span.TraceId);
    }

    [Fact] // a call made while a stream is read, under a span of its own, is a child of that span
    public async Task ASpanStartedInsideACapturedContextIsTheParent()
    {
        _server.Handler = _ => Reply.Json(Completion);
        var sub = Chat();
        Tracing.Span? tool = null;
        var own = new OwnLoop(async () =>
        {
            using var scope = LogTideScope.Create();
            tool = _server.LogTide.StartSpan("tool");
            await sub.CompleteChatAsync("hi");
            _server.LogTide.FinishSpan(tool);
        });
        await own.WithLogTide(_server.LogTide).GetResponseAsync("other");
        var span = (await _server.Spans()).Single(s => s.Name == "chat m");
        Assert.Equal(tool!.SpanId, span.ParentSpanId);
    }

    // 4, A09: resources, links and video at any depth

    [Fact]
    public async Task EmbeddedResourcesAndLinksAreRemoved()
    {
        using (_server.LogTide.StartAiCall(new AiCallInfo
        {
            CaptureContent = true, Operation = "execute_tool", ToolName = "t",
            ToolArguments = """
                {"a":{"type":"resource","resource":{"uri":"https://f/SECRET1","mimeType":"text/plain","blob":"U0VDUkVU"}},
                 "b":{"type":"resource","resource":{"uri":"file:///SECRET2","text":"SECRET3"}},
                 "c":{"type":"resource_link","uri":"https://f/SECRET4","name":"SECRET5"},
                 "d":{"type":"video","url":"https://f/SECRET6"},
                 "e":{"type":"url","url":"https://f/SECRET7"},
                 "f":{"type":"video_url","video_url":{"url":"https://f/SECRET8"}},
                 "g":[{"uri":"https://f/SECRET9","blob":"U0VDUkVU"}],
                 "kept":"https://kept.example"}
                """,
        })) { }
        var arguments = (string)(await _server.Span())["gen_ai.tool.call.arguments"]!;
        Assert.DoesNotContain("SECRET", arguments);
        Assert.DoesNotContain("U0VDUkVU", arguments);
        Assert.Contains("https://kept.example", arguments);
    }

    // 5, A16: what is open is exported on close and at process end

    [Theory]
    [InlineData("openai")]
    [InlineData("anthropic")]
    [InlineData("ichatclient")]
    [InlineData("manual")]
    public async Task AnOpenStreamIsExportedOnCloseWithWhatCame(string kind)
    {
        var release = new TaskCompletionSource();
        _server.Handler = _ => Reply.Events(kind == "anthropic" ? MessageStart : Chunk) with { Hold = release.Task };
        Func<Task> read = () => Task.CompletedTask;
        if (kind == "openai")
        {
            var stream = Chat().CompleteChatStreamingAsync("hi").GetAsyncEnumerator();
            await stream.MoveNextAsync();
        }
        else if (kind == "anthropic")
        {
            var stream = Anthropic().Messages.CreateStreaming(Ask()).GetAsyncEnumerator();
            await stream.MoveNextAsync();
        }
        else if (kind == "ichatclient")
        {
            var stream = new ChatClient("m", Key, Options()).AsIChatClient().WithLogTide(_server.LogTide)
                .GetStreamingResponseAsync("hi").GetAsyncEnumerator();
            await stream.MoveNextAsync();
        }
        else _server.LogTide.StartAiCall(new AiCallInfo { Model = "m" }).RecordResponse(new AiResponse { Model = "m2" });

        var received = DateTimeOffset.UtcNow;
        await Task.Delay(300);
        var before = await _server.ExportedSpans();
        await _server.LogTide.DisposeAsync();
        release.SetResult();

        Assert.Empty(before);
        var span = Assert.Single(await _server.ExportedSpans());
        Assert.Equal(kind == "anthropic" ? "claude2" : "m2", span["gen_ai.response.model"]);
        Assert.Equal(1, span.Status);
        if (kind != "manual") Assert.True(span.End < received.AddMilliseconds(150), "ends at the last byte");
    }

    [Fact]
    public async Task AnAbandonedStreamEndsAtItsLastByte()
    {
        var release = new TaskCompletionSource();
        _server.Handler = _ => Reply.Events(Chunk) with { Hold = release.Task };
        var stream = Chat().CompleteChatStreamingAsync("hi").GetAsyncEnumerator();
        await stream.MoveNextAsync();
        var received = DateTimeOffset.UtcNow;
        await Task.Delay(300);
        await stream.DisposeAsync();
        release.SetResult();
        Assert.True((await _server.Span()).End < received.AddMilliseconds(150));
    }

    [Fact] // a process that ends with a stream open, and disposes nothing
    public async Task AnOpenStreamIsExportedAtProcessEnd()
    {
        var release = new TaskCompletionSource();
        _server.Handler = _ => Reply.Events(Chunk) with { Hold = release.Task };
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "LogTide.SDK.AI.ExitProbe.dll"));
        start.ArgumentList.Add(_server.Url);
        using var process = Process.Start(start)!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var errors = await process.StandardError.ReadToEndAsync(limit.Token);
        await process.WaitForExitAsync(limit.Token);
        release.SetResult();
        Assert.True(process.ExitCode == 0, errors);
        var span = Assert.Single(await _server.ExportedSpans());
        Assert.Equal("chat gpt-exit", span.Name);
        Assert.Equal("m2", span["gen_ai.response.model"]);
    }

    // 6: the provider's message, and nothing for embeddings

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheErrorMessageIsRecordedWithContentOn(bool streaming)
    {
        _server.Handler = _ => Reply.Json("""{"error":{"message":"bad MARKER"}}""", 400);
        var chat = Chat(new AiOptions { CaptureContent = true });
        await Assert.ThrowsAsync<ClientResultException>(() => streaming
            ? Count(chat.CompleteChatStreamingAsync("hi"))
            : chat.CompleteChatAsync("hi"));
        var span = await _server.Span();
        Assert.Contains("bad MARKER", Assert.Single(span.Events));
    }

    [Fact]
    public async Task NothingOfAnEmbeddingInputIsRecordedThroughAnError()
    {
        _server.Handler = _ => Reply.Json("""{"error":{"message":"bad input SECRETEMBED"}}""", 400);
        var embeddings = new LogTideOpenAIClient(_server.LogTide, Key, Options(), new AiOptions { CaptureContent = true })
            .GetEmbeddingClient("e");
        await Assert.ThrowsAsync<ClientResultException>(() => embeddings.GenerateEmbeddingAsync("SECRETEMBED"));
        using (var call = _server.LogTide.StartAiCall(new AiCallInfo { Operation = "embeddings", CaptureContent = true }))
            call.RecordError(new InvalidOperationException("SECRETEMBED"));
        Assert.Equal(2, (await _server.Spans()).Count);
        Assert.DoesNotContain("SECRETEMBED", await _server.Export());
    }

    // 7: a call cancelled before it is sent

    [Theory]
    [InlineData("openai", false)]
    [InlineData("openai", true)]
    [InlineData("anthropic", false)]
    [InlineData("anthropic", true)]
    public async Task ACallCancelledBeforeSendingHasASpan(string provider, bool streaming)
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => (provider, streaming) switch
        {
            ("openai", false) => Chat().CompleteChatAsync([new UserChatMessage("hi")], null, cts.Token),
            ("openai", true) => Count(Chat().CompleteChatStreamingAsync([new UserChatMessage("hi")], null, cts.Token)),
            (_, false) => Anthropic().Messages.Create(Ask(), cts.Token),
            _ => Count(Anthropic().Messages.CreateStreaming(Ask(), cts.Token)),
        });
        var spans = await _server.Spans();
        // the OpenAI client does not start a stream whose token is cancelled already
        if (provider == "openai" && streaming && spans.Count == 0) return;
        Assert.Equal(streaming ? 1 : 2, Assert.Single(spans).Status);
    }

    // a handler added by hand cannot ask for the caller's token: a timeout is still a failure

    [Theory]
    [InlineData("headers")]
    [InlineData("silence")]
    [InlineData("cancelled")]
    public async Task AHandAddedHandlerTellsATimeoutFromACancellation(string how)
    {
        var release = new TaskCompletionSource();
        _server.Handler = _ => how == "headers"
            ? Reply.Events(MessageStart) with { Delay = TimeSpan.FromSeconds(5) }
            : Reply.Events(MessageStart) with { Hold = release.Task };
        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = "k", BaseUrl = _server.Url, MaxRetries = 0,
            Timeout = how == "headers" ? TimeSpan.FromMilliseconds(300) : null,
            StreamIdleTimeout = TimeSpan.FromMilliseconds(300),
            Handlers = [new LogTideAnthropicHandler(_server.LogTide, streamIdleTimeout: TimeSpan.FromMilliseconds(300))],
        });
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in client.Messages.CreateStreaming(Ask(), cts.Token))
                if (how == "cancelled") cts.CancelAfter(20);
        });
        release.SetResult();
        Assert.Equal(how == "cancelled" ? 1 : 2, (await _server.Span()).Status);
    }

    // section 6: the OpenAI client's own spans

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task TheOpenAiClientsOwnSpansAreOffOnOurCopy(bool keep, int expected)
    {
        const string name = "OpenAI.Experimental.EnableOpenTelemetry";
        var theirs = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name.StartsWith("OpenAI"),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = theirs.Add,
        };
        ActivitySource.AddActivityListener(listener);
        _server.Handler = r => r.Path.EndsWith("responses")
            ? Reply.Json("""{"id":"r1","object":"response","created_at":1,"status":"completed","model":"m2","output":[],"tools":[],"parallel_tool_calls":true}""")
            : Reply.Json(Completion);
        AppContext.SetSwitch(name, true);
        try
        {
            var client = new LogTideOpenAIClient(_server.LogTide, Key, Options(), keepClientTelemetry: keep);
            await client.GetChatClient("m").CompleteChatAsync("hi");
            Assert.Equal(expected, theirs.Count);
            await client.GetResponsesClient().CreateResponseAsync("m", "hi");
            Assert.Equal(expected * 2, theirs.Count);
            await new LogTideChatClient(_server.LogTide, "m", Key, Options(), keepClientTelemetry: keep).CompleteChatAsync("hi");
            Assert.Equal(expected * 3, theirs.Count);
            theirs.Clear();
            await new ChatClient("m", Key, Options()).CompleteChatAsync("hi");
            Assert.Single(theirs);
        }
        finally
        {
            AppContext.SetSwitch(name, false);
        }
    }

    // A18: an unusual value drops at most itself

    [Fact]
    public async Task AnUnusualValueDropsOnlyItself()
    {
        _server.Handler = _ => Reply.Json("""
            {"id":["x"],"object":"chat.completion","created":1,"model":"m2","choices":[{"index":0,"message":{"role":"assistant","content":"answer"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
            """);
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 80)) + "1" + new string('}', 80);
        var body = """
            {"model":["m"],"messages":[
              {"role":["user"],"content":"first"},
              {"role":"user","content":5},
              {"role":"assistant","content":null,"tool_calls":[{"id":["i"],"type":"function","function":{"name":["n"],"arguments":"{\"k\":1,\"k\":2}"}}]},
              {"role":"user","content":[{"type":["text"],"text":"odd"},{"type":"text","text":"last"}],"extra":DEEP}]}
            """.Replace("DEEP", deep);
        var chat = Chat(new AiOptions { CaptureContent = true });
        await chat.CompleteChatAsync(System.ClientModel.BinaryContent.Create(BinaryData.FromString(body)), new RequestOptions());
        using (var call = _server.LogTide.StartAiCall(new AiCallInfo
        {
            CaptureContent = true,
            InputMessages = [new AiMessage("user", null!, AiPart.Text("kept")), null!],
        })) { }

        var spans = await _server.Spans();
        var input = (string)spans[0]["gen_ai.input.messages"]!;
        Assert.Contains("first", input);
        Assert.Contains("last", input);
        Assert.Equal(10, spans[0].Input);
        Assert.Contains("answer", (string)spans[0]["gen_ai.output.messages"]!);
        Assert.Contains("kept", (string)spans[1]["gen_ai.input.messages"]!);
    }
}
