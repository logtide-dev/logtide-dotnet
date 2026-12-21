using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using LogTide.SDK.Core;
using LogTide.SDK.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Embeddings;
using OpenAI.Responses;
using ChatMessage = OpenAI.Chat.ChatMessage;

namespace LogTide.SDK.AI.Tests;

public sealed class OpenAITests : IAsyncLifetime
{
    private FakeServer _server = null!;
    public async Task InitializeAsync() => _server = await FakeServer.Start();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private OpenAIClientOptions Options(int retries = 0) => new()
    {
        Endpoint = new Uri(_server.Url + "/v1"),
        RetryPolicy = new ClientRetryPolicy(retries),
    };

    private LogTideOpenAIClient Client(AiOptions? ai = null, int retries = 0) =>
        new(_server.LogTide, new ApiKeyCredential("sk-test"), Options(retries), ai);

    private ChatClient Chat(AiOptions? ai = null, int retries = 0) => Client(ai, retries).GetChatClient("gpt-test");

    private static string Completion(string content = "hello", string usage =
        """{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}""") =>
        $$"""
        {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"gpt-test-2","choices":[{"index":0,
        "message":{"role":"assistant","content":"{{content}}"},"finish_reason":"stop"}],"usage":{{usage}}}
        """;

    private static string Chunk(string delta, string? finish = null) =>
        "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-test-2\"," +
        $"\"choices\":[{{\"index\":0,\"delta\":{delta},\"finish_reason\":{(finish == null ? "null" : $"\"{finish}\"")}}}]}}\n\n";

    private static readonly string UsageChunk =
        "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-test-2\",\"choices\":[]," +
        "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}\n\n";

    private const string Done = "data: [DONE]\n\n";

    private static Reply Streamed(string word = "hello") => Reply.Events(
        Chunk($"{{\"role\":\"assistant\",\"content\":\"{word}\"}}"), Chunk("{\"content\":\"!\"}"), Chunk("{}", "stop"), UsageChunk, Done);

    private static async Task<string> Read(AsyncCollectionResult<StreamingChatCompletionUpdate> stream)
    {
        var text = "";
        await foreach (var update in stream)
            foreach (var part in update.ContentUpdate) text += part.Text;
        return text;
    }

    private static void AssertChat(ExportedSpan span)
    {
        Assert.Equal("chat gpt-test", span.Name);
        Assert.Equal(3, span.Kind);
        Assert.Equal("chat", span["gen_ai.operation.name"]);
        Assert.Equal("openai", span["gen_ai.provider.name"]);
        Assert.Equal("gpt-test", span["gen_ai.request.model"]);
        Assert.Equal("gpt-test-2", span["gen_ai.response.model"]);
        Assert.Equal("chatcmpl-1", span["gen_ai.response.id"]);
        Assert.Equal("stop", span["gen_ai.response.finish_reasons"]);
        Assert.Equal(10, span.Input);
        Assert.Equal(5, span.Output);
    }

    [Fact] // A01
    public async Task RecordsAPlainCall()
    {
        _server.Replies.Enqueue(Reply.Json(Completion()));
        ChatCompletion completion = await Chat().CompleteChatAsync(new UserChatMessage("hi"));
        Assert.Equal("hello", completion.Content[0].Text);
        var span = await _server.Span();
        AssertChat(span);
        Assert.Equal(1, span.Status);
        Assert.DoesNotContain(span.Attributes.Keys, k => k.Contains("messages") || k.Contains("cache"));
    }

    [Fact] // A01, synchronous
    public async Task RecordsASynchronousCall()
    {
        _server.Replies.Enqueue(Reply.Json(Completion()));
        var chat = Chat();
        await Task.Run(() => chat.CompleteChat(new UserChatMessage("hi")));
        AssertChat(await _server.Span());
    }

    [Fact] // A02
    public async Task RecordsAStreamReadToTheEnd()
    {
        _server.Replies.Enqueue(Streamed());
        Assert.Equal("hello!", await Read(Chat().CompleteChatStreamingAsync(new UserChatMessage("hi"))));
        AssertChat(await _server.Span());
    }

    [Fact] // A02, synchronous
    public async Task RecordsASynchronousStream()
    {
        _server.Replies.Enqueue(Streamed());
        var chat = Chat();
        await Task.Run(() => Assert.Equal(4, chat.CompleteChatStreaming(new UserChatMessage("hi")).Count()));
        AssertChat(await _server.Span());
    }

    [Fact] // A03
    public async Task AnAbandonedStreamIsNotAnError()
    {
        var release = new TaskCompletionSource();
        _server.Replies.Enqueue(Reply.Events(Chunk("{\"content\":\"a\"}")) with { Hold = release.Task });
        await foreach (var _ in Chat().CompleteChatStreamingAsync(new UserChatMessage("hi"))) break;
        var span = await _server.Span();
        release.SetResult();
        Assert.Equal(1, span.Status);
        Assert.Equal("gpt-test-2", span["gen_ai.response.model"]);
        Assert.Null(span.Output);
    }

    [Fact] // A03, cancelled while waiting for the next chunk
    public async Task ACancelledStreamIsNotAnError()
    {
        var release = new TaskCompletionSource();
        _server.Replies.Enqueue(Reply.Events(Chunk("{\"content\":\"a\"}")) with { Hold = release.Task });
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Chat().CompleteChatStreamingAsync([new UserChatMessage("hi")], cancellationToken: cts.Token))
                cts.CancelAfter(20);
        });
        release.SetResult();
        Assert.Equal(1, (await _server.Span()).Status);
    }

    [Fact] // A03, cancelled before the first byte; aborting a call that does not stream is an error
    public async Task CancellingBeforeTheAnswer()
    {
        _server.Handler = _ => Reply.Json(Completion()) with { Delay = TimeSpan.FromSeconds(5) };
        using var streaming = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Chat().CompleteChatStreamingAsync([new UserChatMessage("hi")], cancellationToken: streaming.Token)) { }
        });
        Assert.Equal(1, (await _server.Span()).Status);

        using var plain = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Chat().CompleteChatAsync([new UserChatMessage("hi")], cancellationToken: plain.Token));
        Assert.Equal(2, (await _server.Spans())[1].Status);
    }

    [Fact] // A04
    public async Task AStreamThatFailsMidwayIsAnError()
    {
        _server.Replies.Enqueue(Reply.Events(Chunk("{\"content\":\"a\"}")) with { Cut = true });
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Read(Chat().CompleteChatStreamingAsync(new UserChatMessage("hi"))));
        var span = await _server.Span();
        Assert.Equal(2, span.Status);
        Assert.Equal(error.GetType().Name, span["error.type"]);
        Assert.Equal("gpt-test-2", span["gen_ai.response.model"]);
    }

    [Theory] // A05
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderErrorReachesTheCaller(bool streaming)
    {
        _server.Replies.Enqueue(Reply.Json("""{"error":{"message":"bad MARKER","type":"invalid_request_error"}}""", 400));
        var chat = Chat();
        var error = await Assert.ThrowsAsync<ClientResultException>(async () =>
        {
            if (streaming) await Read(chat.CompleteChatStreamingAsync(new UserChatMessage("hi")));
            else await chat.CompleteChatAsync(new UserChatMessage("hi"));
        });
        Assert.Equal(400, error.Status);
        Assert.Contains("bad MARKER", error.Message);
        var span = await _server.Span();
        Assert.Equal(2, span.Status);
        Assert.Equal("ClientResultException", span["error.type"]);
        Assert.Equal(400L, span["http.response.status_code"]);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // one span per call, retries included
    public async Task RetriesAreOneSpan()
    {
        _server.Replies.Enqueue(Reply.Json("""{"error":{"message":"slow down"}}""", 429));
        _server.Replies.Enqueue(Reply.Json(Completion()));
        await Chat(retries: 2).CompleteChatAsync(new UserChatMessage("hi"));
        AssertChat(await _server.Span());
        Assert.Equal(2, _server.Requests.Count);
    }

    private const string ToolCompletion = """
        {"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"gpt-test-2","choices":[{"index":0,"message":
        {"role":"assistant","content":null,"tool_calls":[{"id":"call_1","type":"function","function":{"name":"get_order",
        "arguments":"{\"id\":\"MARKER-args\"}"}}]},"finish_reason":"tool_calls"}]}
        """;

    [Theory] // A06, A09
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsToolCalls(bool streaming)
    {
        if (streaming)
            _server.Replies.Enqueue(Reply.Events(
                Chunk("{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"get_order\",\"arguments\":\"{\\\"id\\\":\"}}]}"),
                Chunk("{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"\\\"MARKER-args\\\"}\"}}]}"),
                Chunk("{}", "tool_calls"), Done));
        else _server.Replies.Enqueue(Reply.Json(ToolCompletion));

        var chat = Chat(new AiOptions { CaptureContent = true });
        List<ChatMessage> messages =
        [
            new SystemChatMessage("be brief"),
            new AssistantChatMessage([ChatToolCall.CreateFunctionToolCall("call_0", "get_order", BinaryData.FromString("{}"))]),
            new ToolChatMessage("call_0", "shipped"),
        ];
        if (streaming) await Read(chat.CompleteChatStreamingAsync(messages));
        else await chat.CompleteChatAsync(messages);

        var span = await _server.Span();
        Assert.Equal("tool_calls", span["gen_ai.response.finish_reasons"]);
        var output = (string)span["gen_ai.output.messages"]!;
        Assert.Equal("""[{"role":"assistant","parts":[{"type":"tool_call","id":"call_1","name":"get_order","arguments":{"id":"MARKER-args"}}],"finish_reason":"tool_calls"}]""", output);
        var input = (string)span["gen_ai.input.messages"]!;
        Assert.Contains("""{"type":"tool_call_response","id":"call_0","response":"shipped"}""", input);
        Assert.Contains("be brief", input);
    }

    [Theory] // A07: OpenAI already counts cached tokens in the input
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedTokensAreNotAddedTwice(bool responses)
    {
        if (responses)
        {
            _server.Replies.Enqueue(Reply.Json(Response("completed",
                """{"input_tokens":100,"input_tokens_details":{"cached_tokens":60,"cache_write_tokens":7},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":105}""")));
            await Client().GetResponsesClient().CreateResponseAsync("gpt-test", "hi");
        }
        else
        {
            _server.Replies.Enqueue(Reply.Json(Completion(usage:
                """{"prompt_tokens":100,"completion_tokens":5,"total_tokens":105,"prompt_tokens_details":{"cached_tokens":60,"cache_write_tokens":7}}""")));
            await Chat().CompleteChatAsync(new UserChatMessage("hi"));
        }
        var span = await _server.Span();
        Assert.Equal(100, span.Input);
        Assert.Equal(60, span.CacheRead);
        Assert.Equal(7, span.CacheWrite);
    }

    [Theory] // A08
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoContentLeavesWithCaptureOff(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? Streamed("MARKER-answer") : Reply.Json(Completion("MARKER-answer")));
        _server.Replies.Enqueue(Reply.Json("""{"error":{"message":"MARKER-error","type":"x"}}""", 400));
        _server.Replies.Enqueue(Reply.Json(ToolCompletion));
        _server.Replies.Enqueue(Reply.Events("data: {\"error\":{\"message\":\"MARKER-streamerror\",\"code\":\"server_error\"}}\n\n"));
        var chat = Chat();
        List<ChatMessage> messages = [new SystemChatMessage("MARKER-system"), new UserChatMessage("MARKER-prompt"), new ToolChatMessage("c", "MARKER-result")];
        for (var i = 0; i < 4; i++)
        {
            try
            {
                if (streaming) await Read(chat.CompleteChatStreamingAsync(messages));
                else await chat.CompleteChatAsync(messages);
            }
            catch (Exception) { }
        }
        Assert.Equal(4, (await _server.Spans()).Count);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // A09: files and links are reduced to type and size
    public async Task ContentLeavesOutFilesAndLinks()
    {
        _server.Replies.Enqueue(Reply.Json(Completion("sure")));
        await Chat(new AiOptions { CaptureContent = true }).CompleteChatAsync(new UserChatMessage(
            ChatMessageContentPart.CreateTextPart("look at https://kept.example"),
            ChatMessageContentPart.CreateImagePart(new Uri("https://secret.example/a.png")),
            ChatMessageContentPart.CreateImagePart(BinaryData.FromBytes(new byte[30]), "image/png"),
            ChatMessageContentPart.CreateFilePart(BinaryData.FromBytes(new byte[33]), "application/pdf", "MARKER.pdf")));
        var input = (string)(await _server.Span())["gen_ai.input.messages"]!;
        Assert.Equal("""[{"role":"user","parts":[{"type":"text","content":"look at https://kept.example"},{"type":"uri","modality":"image"},{"type":"blob","modality":"image","mime_type":"image/png","size":30},{"type":"blob","modality":"file","mime_type":"application/pdf","size":33}]}]""", input);
    }

    [Fact] // A10, also for a stream read outside the conversation that made it
    public async Task TheConversationIsThatOfTheCall()
    {
        _server.Handler = r => r.Body.Contains("\"stream\":true") ? Streamed() : Reply.Json(Completion());
        var chat = Chat(new AiOptions { ConversationId = "from-options" });

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => LogTideAi.WithConversation($"c{i}", async () =>
        {
            await Task.Yield();
            await chat.CompleteChatAsync(new UserChatMessage($"c{i}"));
        })));
        var later = LogTideAi.WithConversation("lazy", () => chat.CompleteChatStreamingAsync(new UserChatMessage("lazy")));
        var sync = LogTideAi.WithConversation("lazy-sync", () => chat.CompleteChatStreaming(new UserChatMessage("lazy")));
        await LogTideAi.WithConversation("other", () => Read(later));
        await Task.Run(() => sync.Count());
        await chat.CompleteChatAsync(new UserChatMessage("x"));

        var ids = (await _server.Spans()).Select(s => (string)s["gen_ai.conversation.id"]!).Order().ToList();
        Assert.Equal(["c0", "c1", "c2", "c3", "c4", "c5", "from-options", "lazy", "lazy-sync"], ids);
    }

    [Fact] // the parent is that of the call too
    public async Task ALazyStreamKeepsItsParent()
    {
        _server.Replies.Enqueue(Streamed());
        var chat = Chat();
        AsyncCollectionResult<StreamingChatCompletionUpdate> stream;
        Tracing.Span parent;
        using (LogTideScope.Create())
        {
            parent = _server.LogTide.StartSpan("request");
            stream = chat.CompleteChatStreamingAsync(new UserChatMessage("hi"));
            _server.LogTide.FinishSpan(parent);
        }
        await Read(stream);
        var span = (await _server.Spans()).Single(s => s.Name == "chat gpt-test");
        Assert.Equal(parent.SpanId, span.ParentSpanId);
        Assert.Equal(parent.TraceId, span.TraceId);
    }

    [Fact] // A11
    public async Task WithoutAClientTheCallsAreUntouched()
    {
        _server.Replies.Enqueue(Reply.Json(Completion()));
        _server.Replies.Enqueue(Streamed());
        var chat = new LogTideOpenAIClient(null, new ApiKeyCredential("k"), Options()).GetChatClient("gpt-test");
        await chat.CompleteChatAsync(new UserChatMessage("hi"));
        Assert.Equal("hello!", await Read(chat.CompleteChatStreamingAsync(new UserChatMessage("hi"))));
        Assert.Empty(await _server.Spans());
    }

    [Theory] // A12
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABrokenHelperDoesNotAffectTheCall(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? Streamed() : Reply.Json(Completion()));
        var chat = new LogTideOpenAIClient(new BrokenClient(), new ApiKeyCredential("k"), Options(),
            new AiOptions { CaptureContent = true }).GetChatClient("gpt-test");
        if (streaming) Assert.Equal("hello!", await Read(chat.CompleteChatStreamingAsync(new UserChatMessage("hi"))));
        else Assert.Equal("hello", (await chat.CompleteChatAsync(new UserChatMessage("hi"))).Value.Content[0].Text);
    }

    [Fact] // A13
    public async Task RecordsEmbeddingsWithoutTheirInput()
    {
        _server.Replies.Enqueue(Reply.Json("""
            {"object":"list","data":[{"object":"embedding","index":0,"embedding":"AACAPwAAAEA="}],"model":"embed-2",
            "usage":{"prompt_tokens":4,"total_tokens":4}}
            """));
        var result = await Client(new AiOptions { CaptureContent = true }).GetEmbeddingClient("embed").GenerateEmbeddingAsync("MARKER");
        Assert.Equal(2, result.Value.ToFloats().Length);
        var span = await _server.Span();
        Assert.Equal("embeddings embed", span.Name);
        Assert.Equal("embed-2", span["gen_ai.response.model"]);
        Assert.Equal(4, span.Input);
        Assert.Null(span.Output);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    private static string Response(string status, string usage =
        """{"input_tokens":10,"input_tokens_details":{"cached_tokens":0},"output_tokens":5,"output_tokens_details":{"reasoning_tokens":0},"total_tokens":15}""",
        string extra = "") => $$$"""
        {"id":"resp_1","object":"response","created_at":1,"status":"{{{status}}}","model":"gpt-test-2","output":[{"type":"message",
        "id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"MARKER-answer","annotations":[]}]}],
        "tools":[],"parallel_tool_calls":true,"usage":{{{usage}}}{{{extra}}}}
        """;

    private static string Event(string type, string rest) => $"event: {type}\ndata: {{\"type\":\"{type}\",{rest}}}\n\n";

    private static Reply ResponseStream() => Reply.Events(
        Event("response.created", "\"sequence_number\":0,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"status\":\"in_progress\",\"model\":\"gpt-test-2\",\"output\":[],\"tools\":[],\"parallel_tool_calls\":true}"),
        Event("response.output_text.delta", "\"sequence_number\":1,\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":\"MARKER-answer\""),
        Event("response.completed", $"\"sequence_number\":2,\"response\":{Response("completed").ReplaceLineEndings("")}"));

    [Theory] // A01, A02, A09 on the responses API; the finish reason is the status
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsResponses(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? ResponseStream() : Reply.Json(Response("completed")));
        var responses = Client(new AiOptions { CaptureContent = true }).GetResponsesClient();
        await LogTideAi.WithConversation("conv", async () =>
        {
            if (streaming)
                await foreach (var _ in await responses.CreateResponseStreamingAsync("gpt-test", "question")) { }
            else await responses.CreateResponseAsync("gpt-test", "question");
        });
        var span = await _server.Span();
        Assert.Equal("chat gpt-test", span.Name);
        Assert.Equal("resp_1", span["gen_ai.response.id"]);
        Assert.Equal("completed", span["gen_ai.response.finish_reasons"]);
        Assert.Equal("conv", span["gen_ai.conversation.id"]);
        Assert.Equal(10, span.Input);
        Assert.Contains("MARKER-answer", (string)span["gen_ai.output.messages"]!);
        Assert.Contains("question", (string)span["gen_ai.input.messages"]!);
    }

    [Fact] // the provider's own conversation, and a failure inside a successful answer
    public async Task RecordsTheProviderConversationAndAFailedResponse()
    {
        _server.Replies.Enqueue(Reply.Json(Response("failed", extra: ",\"error\":{\"code\":\"server_error\",\"message\":\"MARKER\"}")));
        var options = new CreateResponseOptions("gpt-test", [ResponseItem.CreateUserMessageItem("q")])
        {
            ConversationOptions = new ResponseConversationOptions("conv_42"),
        };
        await Client().GetResponsesClient().CreateResponseAsync(options);
        var span = await _server.Span();
        Assert.Equal("conv_42", span["gen_ai.conversation.id"]);
        Assert.Equal(2, span.Status);
        Assert.Equal("server_error", span["error.type"]);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // a client the application builds itself, or an Azure one, takes the policy
    public async Task ThePolicyRecordsAnyPipelineAndOnlyOnce()
    {
        _server.Replies.Enqueue(Reply.Json(Completion()));
        var options = Options().AddLogTide(_server.LogTide).AddLogTide(_server.LogTide);
        await new ChatClient("gpt-test", new ApiKeyCredential("k"), options).CompleteChatAsync(new UserChatMessage("hi"));
        AssertChat(await _server.Span());
    }

    [Fact] // IChatClient of Microsoft.Extensions.AI.OpenAI goes through the same pipeline, one span
    public async Task RecordsThroughIChatClient()
    {
        _server.Replies.Enqueue(Reply.Json(Completion()));
        _server.Replies.Enqueue(Streamed());
        var chat = Chat().AsIChatClient();
        await chat.GetResponseAsync("hi");
        await foreach (var _ in chat.GetStreamingResponseAsync("hi")) { }
        var spans = await _server.Spans();
        Assert.Equal(2, spans.Count);
        Assert.All(spans, AssertChat);
    }

    [Fact] // the client's own spans are off by default: nothing is counted twice
    public async Task TheCallIsNotCountedTwice()
    {
        var theirs = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name.StartsWith("OpenAI"),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => theirs++,
        };
        ActivitySource.AddActivityListener(listener);
        _server.Replies.Enqueue(Reply.Json(Completion()));
        await Chat().CompleteChatAsync(new UserChatMessage("hi"));
        Assert.Equal(0, theirs);
        AssertChat(await _server.Span());
    }

    [Theory] // A15: every lazy stream, made in a conversation and read outside it
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EveryLazyStreamIsRecordedOnce(bool synchronous, bool fails)
    {
        _server.Replies.Enqueue(fails ? Reply.Json("""{"error":{"message":"no"}}""", 400) : Streamed());
        var chat = Chat();
        Action read;
        if (synchronous)
        {
            var stream = LogTideAi.WithConversation("conv", () => chat.CompleteChatStreaming(new UserChatMessage("hi")));
            read = () => stream.Count();
        }
        else
        {
            var stream = LogTideAi.WithConversation("conv", () => chat.CompleteChatStreamingAsync(new UserChatMessage("hi")));
            read = () => Read(stream).GetAwaiter().GetResult();
        }
        Assert.Empty(_server.Requests);
        if (fails) await Assert.ThrowsAsync<ClientResultException>(() => Task.Run(read));
        else await Task.Run(read);

        var span = await _server.Span();
        Assert.Equal("conv", span["gen_ai.conversation.id"]);
        Assert.Equal(fails ? 2 : 1, span.Status);
    }

    [Theory] // A03, A04, A05 on a responses stream
    [InlineData("abandoned")]
    [InlineData("cut")]
    [InlineData("error")]
    public async Task AResponsesStreamThatDoesNotFinish(string how)
    {
        var release = new TaskCompletionSource();
        var started = Event("response.created", "\"sequence_number\":0,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"status\":\"in_progress\",\"model\":\"gpt-test-2\",\"output\":[],\"tools\":[],\"parallel_tool_calls\":true}");
        _server.Replies.Enqueue(how switch
        {
            "abandoned" => Reply.Events(started) with { Hold = release.Task },
            "cut" => Reply.Events(started) with { Cut = true },
            _ => Reply.Json("""{"error":{"message":"MARKER"}}""", 400),
        });
        var responses = Client().GetResponsesClient();
        var error = await Record.ExceptionAsync(async () =>
        {
            await using var stream = await responses.CreateResponseStreamingAsync("gpt-test", "q");
            await foreach (var _ in stream)
                if (how == "abandoned") break;
        });
        var span = await _server.Span();
        release.SetResult();
        Assert.Equal(how == "abandoned" ? 1 : 2, span.Status);
        Assert.Equal(how == "abandoned", error == null);
        if (how != "error") Assert.Equal("gpt-test-2", span["gen_ai.response.model"]);
    }

    [Fact] // the bytes the client reads are the bytes the provider sent
    public async Task TheBodyReachesTheCallerUnchanged()
    {
        var sent = Chunk("{\"content\":\"perch\u00e9 \U0001F600\"}") + Done;
        _server.Replies.Enqueue(Reply.Events(sent));
        var result = await Chat().CompleteChatAsync(
            BinaryContent.Create(BinaryData.FromString("""{"model":"gpt-test","stream":true,"messages":[]}""")),
            new RequestOptions { BufferResponse = false });
        using var reader = new StreamReader(result.GetRawResponse().ContentStream!);
        Assert.Equal(sent, await reader.ReadToEndAsync());
        Assert.Equal("gpt-test-2", (await _server.Span())["gen_ai.response.model"]);
    }

}
