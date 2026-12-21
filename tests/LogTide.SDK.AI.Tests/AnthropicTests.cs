using System.Diagnostics;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Helpers.Beta;
using Anthropic.Models.Beta.Messages;
using LogTide.SDK.Anthropic;
using LogTide.SDK.Core;
using Microsoft.Extensions.AI;
using Plain = Anthropic.Models.Messages;

namespace LogTide.SDK.AI.Tests;

public sealed class AnthropicTests : IAsyncLifetime
{
    private FakeServer _server = null!;
    public async Task InitializeAsync() => _server = await FakeServer.Start();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private AnthropicClient Raw(int retries = 0) =>
        new(new ClientOptions { ApiKey = "sk-test", BaseUrl = _server.Url, MaxRetries = retries });

    private IAnthropicClient Client(AiOptions? ai = null, int retries = 0) => Raw(retries).WithLogTide(_server.LogTide, ai);

    private static Plain.MessageCreateParams Ask(string question = "hi") => new()
    {
        Model = "claude-test",
        MaxTokens = 64,
        Messages = [new Plain.UserMessageParam { Content = question }],
    };

    private static MessageCreateParams BetaAsk(string question = "hi") => new()
    {
        Model = "claude-test",
        MaxTokens = 64,
        Messages = [new BetaUserMessageParam { Content = question }],
    };

    private const string Usage = """{"input_tokens":10,"output_tokens":5}""";

    private static string Message(string text = "hello", string usage = Usage, string? content = null, string stop = "end_turn") =>
        $$"""
        {"id":"msg_1","type":"message","role":"assistant","model":"claude-test-2",
        "content":{{content ?? $$"""[{"type":"text","text":"{{text}}"}]"""}},
        "stop_reason":"{{stop}}","stop_sequence":null,"usage":{{usage}}}
        """;

    private const string ToolContent =
        """[{"type":"tool_use","id":"toolu_1","name":"get_order","input":{"id":"MARKER-args"}}]""";

    private static string Event(string type, string rest) => $"event: {type}\ndata: {{\"type\":\"{type}\",{rest}}}\n\n";

    private static string Start(string usage = """{"input_tokens":10,"output_tokens":1}""") => Event("message_start",
        "\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"claude-test-2\",\"content\":[]," +
        $"\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{usage}}}");

    private static readonly string TextStart = Event("content_block_start", "\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}");
    private static string Delta(string text) => Event("content_block_delta", $"\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":\"{text}\"}}");
    private static string End(string stop = "end_turn") =>
        Event("content_block_stop", "\"index\":0") +
        Event("message_delta", $"\"delta\":{{\"stop_reason\":\"{stop}\",\"stop_sequence\":null}},\"usage\":{{\"output_tokens\":5}}") +
        Event("message_stop", "\"_\":0");

    private static Reply Streamed(string word = "hello") => Reply.Events(Start(), TextStart, Delta(word), Delta("!"), End());

    private static Reply ToolStreamed() => Reply.Events(Start(),
        Event("content_block_start", "\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"get_order\",\"input\":{}}"),
        Event("content_block_delta", "\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"id\\\":\\\"MARKER-args\\\"}\"}"),
        End("tool_use"));

    private static readonly Reply Overloaded =
        Reply.Json("""{"type":"error","error":{"type":"overloaded_error","message":"MARKER-error"}}""", 529);

    private static readonly Reply BadRequest =
        Reply.Json("""{"type":"error","error":{"type":"invalid_request_error","message":"MARKER-error"}}""", 400);

    private static async Task<int> Count<T>(IAsyncEnumerable<T> source)
    {
        var count = 0;
        await foreach (var _ in source) count++;
        return count;
    }

    private static void AssertChat(ExportedSpan span)
    {
        Assert.Equal("chat claude-test", span.Name);
        Assert.Equal(3, span.Kind);
        Assert.Equal("anthropic", span["gen_ai.provider.name"]);
        Assert.Equal("claude-test", span["gen_ai.request.model"]);
        Assert.Equal("claude-test-2", span["gen_ai.response.model"]);
        Assert.Equal("msg_1", span["gen_ai.response.id"]);
        Assert.Equal(10, span.Input);
        Assert.Equal(5, span.Output);
    }

    [Theory] // A01, A02, on both message APIs
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecordsACall(bool beta, bool streaming)
    {
        _server.Replies.Enqueue(streaming ? Streamed() : Reply.Json(Message()));
        var client = Client();
        if (streaming)
            Assert.Equal(7, beta
                ? await Count(client.Beta.Messages.CreateStreaming(BetaAsk()))
                : await Count(client.Messages.CreateStreaming(Ask())));
        else if (beta) Assert.Equal("msg_1", (await client.Beta.Messages.Create(BetaAsk())).ID);
        else Assert.Equal("msg_1", (await client.Messages.Create(Ask())).ID);

        var span = await _server.Span();
        AssertChat(span);
        Assert.Equal("end_turn", span["gen_ai.response.finish_reasons"]);
        Assert.Equal(1, span.Status);
        Assert.DoesNotContain(span.Attributes.Keys, k => k.Contains("messages") || k.Contains("cache") || k.Contains("resend"));
    }

    [Theory] // raw responses: recorded when read, and the raw access keeps working
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsRawResponses(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? Streamed() : Reply.Json(Message()));
        var client = Client();
        if (streaming)
        {
            using var response = await client.Messages.WithRawResponse.CreateStreaming(Ask());
            Assert.Equal(7, await Count(response.Enumerate()));
        }
        else
        {
            using var response = await client.Messages.WithRawResponse.Create(Ask());
            Assert.Equal("msg_1", (await response.Deserialize()).ID);
        }
        AssertChat(await _server.Span());
    }

    [Fact] // a raw response the caller does not read is not read for them
    public async Task AnUnreadResponseEndsWhenDisposed()
    {
        _server.Replies.Enqueue(Reply.Json(Message()));
        var response = await Client().Messages.WithRawResponse.Create(Ask());
        Assert.Empty(await _server.Spans());
        response.Dispose();
        Assert.Null((await _server.Span()).Output);
    }

    [Fact] // A03: the placeholder output count is not recorded
    public async Task AnAbandonedStreamIsNotAnError()
    {
        var release = new TaskCompletionSource();
        _server.Replies.Enqueue(Reply.Events(Start(), TextStart, Delta("a")) with { Hold = release.Task });
        await foreach (var _ in Client().Messages.CreateStreaming(Ask())) break;
        var span = await _server.Span();
        release.SetResult();
        Assert.Equal(1, span.Status);
        Assert.Equal("claude-test-2", span["gen_ai.response.model"]);
        Assert.Null(span.Output);
    }

    [Fact] // A03
    public async Task ACancelledStreamIsNotAnError()
    {
        var release = new TaskCompletionSource();
        _server.Replies.Enqueue(Reply.Events(Start(), TextStart, Delta("a")) with { Hold = release.Task });
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Client().Messages.CreateStreaming(Ask(), cts.Token)) cts.CancelAfter(20);
        });
        release.SetResult();
        Assert.Equal(1, (await _server.Span()).Status);
    }

    [Theory] // A03: cancelled before the first byte; aborting a call that does not stream is an error
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task CancellingBeforeTheAnswer(bool streaming, int status)
    {
        _server.Replies.Enqueue(Reply.Json(Message()) with { Delay = TimeSpan.FromSeconds(5) });
        using var cts = new CancellationTokenSource(150);
        var client = Client();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => streaming
            ? Count(client.Messages.CreateStreaming(Ask(), cts.Token))
            : client.Messages.Create(Ask(), cts.Token));
        Assert.Equal(status, (await _server.Span()).Status);
    }

    [Fact] // a timeout of the client's own is a failure
    public async Task ATimeoutIsAnError()
    {
        _server.Replies.Enqueue(Reply.Json(Message()) with { Delay = TimeSpan.FromSeconds(5) });
        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = "k", BaseUrl = _server.Url, MaxRetries = 0, Timeout = TimeSpan.FromMilliseconds(150),
        }).WithLogTide(_server.LogTide);
        await Assert.ThrowsAnyAsync<Exception>(() => Count(client.Messages.CreateStreaming(Ask())));
        Assert.Equal(2, (await _server.Span()).Status);
    }

    [Fact] // the client's idle timeout is a failure, not an abandoned stream
    public async Task AStreamThatGoesSilentIsAnError()
    {
        var release = new TaskCompletionSource();
        _server.Replies.Enqueue(Reply.Events(Start()) with { Hold = release.Task });
        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = "k", BaseUrl = _server.Url, MaxRetries = 0, StreamIdleTimeout = TimeSpan.FromMilliseconds(200),
        }).WithLogTide(_server.LogTide);
        await Assert.ThrowsAnyAsync<Exception>(() => Count(client.Messages.CreateStreaming(Ask())));
        release.SetResult();
        Assert.Equal(2, (await _server.Span()).Status);
    }

    [Fact] // A04, a lost connection
    public async Task AStreamCutMidwayIsAnError()
    {
        _server.Replies.Enqueue(Reply.Events(Start(), TextStart, Delta("a")) with { Cut = true });
        await Assert.ThrowsAnyAsync<Exception>(() => Count(Client().Messages.CreateStreaming(Ask())));
        var span = await _server.Span();
        Assert.Equal(2, span.Status);
        Assert.NotNull(span["error.type"]);
        Assert.Equal("claude-test-2", span["gen_ai.response.model"]);
    }

    [Fact] // A04, an error event
    public async Task AnErrorEventIsAnError()
    {
        _server.Replies.Enqueue(Reply.Events(Start(),
            Event("error", "\"error\":{\"type\":\"overloaded_error\",\"message\":\"MARKER\"}")));
        await Assert.ThrowsAnyAsync<AnthropicException>(() => Count(Client().Messages.CreateStreaming(Ask())));
        var span = await _server.Span();
        Assert.Equal("overloaded_error", span["error.type"]);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Theory] // A05: the same error as without the helper
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProviderErrorReachesTheCaller(bool streaming)
    {
        Task Call(IAnthropicClient client) => streaming
            ? Count(client.Messages.CreateStreaming(Ask()))
            : client.Messages.Create(Ask());
        _server.Replies.Enqueue(BadRequest);
        _server.Replies.Enqueue(BadRequest);
        var without = await Assert.ThrowsAnyAsync<AnthropicApiException>(() => Call(Raw()));
        var with = await Assert.ThrowsAnyAsync<AnthropicApiException>(() => Call(Client()));
        Assert.Equal(without.GetType(), with.GetType());
        Assert.Equal(without.Message, with.Message);

        var span = await _server.Span();
        Assert.Equal(2, span.Status);
        Assert.Equal("AnthropicBadRequestException", span["error.type"]);
        Assert.Equal(400L, span["http.response.status_code"]);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // the hook is inside the client's retry loop: one span per attempt
    public async Task EveryAttemptIsASpan()
    {
        _server.Replies.Enqueue(Overloaded);
        _server.Replies.Enqueue(Reply.Json(Message()));
        await Client(retries: 2).Messages.Create(Ask());
        var spans = await _server.Spans();
        Assert.Equal(2, spans.Count);
        var failed = spans.Single(s => s.Status == 2);
        var succeeded = spans.Single(s => s.Status == 1);
        Assert.Equal(529L, failed["http.response.status_code"]);
        Assert.Null(failed.Input);
        Assert.Null(failed["http.request.resend_count"]);
        Assert.Equal(1L, succeeded["http.request.resend_count"]);
        AssertChat(succeeded);
    }

    [Theory] // A06, A09
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsToolCalls(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? ToolStreamed() : Reply.Json(Message(content: ToolContent, stop: "tool_use")));
        var client = Client(new AiOptions { CaptureContent = true });
        var request = new Plain.MessageCreateParams
        {
            Model = "claude-test",
            MaxTokens = 64,
            System = "be brief",
            Messages = [new Plain.UserMessageParam { Content = "where is it" }],
        };
        if (streaming) await Count(client.Messages.CreateStreaming(request));
        else await client.Messages.Create(request);

        var span = await _server.Span();
        Assert.Equal("tool_use", span["gen_ai.response.finish_reasons"]);
        Assert.Equal("""[{"role":"assistant","parts":[{"type":"tool_call","id":"toolu_1","name":"get_order","arguments":{"id":"MARKER-args"}}],"finish_reason":"tool_use"}]""",
            span["gen_ai.output.messages"]);
        Assert.Equal("""[{"type":"text","content":"be brief"}]""", span["gen_ai.system_instructions"]);
        Assert.Equal("""[{"role":"user","parts":[{"type":"text","content":"where is it"}]}]""", span["gen_ai.input.messages"]);
    }

    [Fact] // A09: files and links inside tool results, at any depth
    public async Task FilesInsideToolResultsAreRemoved()
    {
        _server.Replies.Enqueue(Reply.Json(Message()));
        var request = Plain.MessageCreateParams.FromRawUnchecked(
            new Dictionary<string, JsonElement>(), new Dictionary<string, JsonElement>(),
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
            {"model":"claude-test","max_tokens":64,"messages":[{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":[
              {"type":"text","text":"see https://kept.example"},
              {"type":"image","source":{"type":"url","url":"https://secret.example/a.png"}},
              {"type":"image","source":{"type":"base64","media_type":"image/png","data":"QUJDREVG"}},
              {"type":"document","source":{"type":"content","content":[{"type":"image","source":{"type":"url","url":"https://secret.example/b"}}]}},
              {"type":"search_result","source":"https://secret.example/c","title":"t","content":[]}
            ]}]}]}
            """)!);
        await Client(new AiOptions { CaptureContent = true }).Messages.Create(request);
        var input = (string)(await _server.Span())["gen_ai.input.messages"]!;
        Assert.Contains("https://kept.example", input);
        Assert.DoesNotContain("secret.example", input);
        Assert.DoesNotContain("QUJDREVG", input);
        Assert.Contains("""{"type":"blob","modality":"image","mime_type":"image/png","size":6}""", input);
    }

    [Theory] // A07: Anthropic counts cached tokens apart, and iterations are all billed
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedTokensAreAddedToTheInput(bool streaming)
    {
        const string cached = """{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":60,"cache_creation_input_tokens":30}""";
        _server.Replies.Enqueue(streaming
            ? Reply.Events(Start(cached), TextStart, Delta("a"), End())
            : Reply.Json(Message(usage: cached)));
        const string iterations = """
            {"input_tokens":1,"output_tokens":1,"iterations":[
            {"type":"compaction","input_tokens":10,"output_tokens":2,"cache_read_input_tokens":20,"cache_creation_input_tokens":0},
            {"type":"message","input_tokens":3,"output_tokens":4,"cache_creation_input_tokens":5}]}
            """;
        _server.Replies.Enqueue(Reply.Json(Message(usage: iterations)));
        var client = Client();
        if (streaming) await Count(client.Messages.CreateStreaming(Ask()));
        else await client.Messages.Create(Ask());
        await client.Messages.Create(Ask());

        var spans = await _server.Spans();
        Assert.Equal(100, spans[0].Input);
        Assert.Equal(60, spans[0].CacheRead);
        Assert.Equal(30, spans[0].CacheWrite);
        Assert.Equal(5, spans[0].Output);
        Assert.Equal(38, spans[1].Input);
        Assert.Equal(6, spans[1].Output);
        Assert.Equal(20, spans[1].CacheRead);
        Assert.Equal(5, spans[1].CacheWrite);
    }

    [Theory] // A08
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoContentLeavesWithCaptureOff(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? Streamed("MARKER-answer") : Reply.Json(Message("MARKER-answer")));
        _server.Replies.Enqueue(BadRequest);
        _server.Replies.Enqueue(streaming ? ToolStreamed() : Reply.Json(Message(content: ToolContent)));
        var client = Client();
        var request = new Plain.MessageCreateParams
        {
            Model = "claude-test", MaxTokens = 64, System = "MARKER-system",
            Messages = [new Plain.UserMessageParam { Content = "MARKER-prompt" }],
        };
        for (var i = 0; i < 3; i++)
        {
            try
            {
                if (streaming) await Count(client.Messages.CreateStreaming(request));
                else await client.Messages.Create(request);
            }
            catch (AnthropicException) { }
        }
        Assert.Equal(3, (await _server.Spans()).Count);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // A10
    public async Task TheConversationIsThatOfTheCall()
    {
        _server.Handler = r => r.Body.Contains("\"stream\":true") ? Streamed() : Reply.Json(Message());
        var client = Client(new AiOptions { ConversationId = "from-options" });
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => LogTideAi.WithConversation($"c{i}", async () =>
        {
            await Task.Yield();
            await client.Messages.Create(Ask());
        })));
        var later = LogTideAi.WithConversation("lazy", () => client.Messages.CreateStreaming(Ask()));
        await LogTideAi.WithConversation("other", () => Count(later));
        await client.Messages.Create(Ask());
        var ids = (await _server.Spans()).Select(s => (string)s["gen_ai.conversation.id"]!).Order().ToList();
        Assert.Equal(["c0", "c1", "c2", "c3", "c4", "c5", "from-options", "lazy"], ids);
    }

    [Fact] // A11
    public async Task WithoutAClientTheSameClientIsReturned()
    {
        var raw = Raw();
        Assert.Same(raw, raw.WithLogTide(null));
        _server.Replies.Enqueue(Reply.Json(Message()));
        await raw.WithLogTide(null).Messages.Create(Ask());
        Assert.Empty(await _server.Spans());
    }

    [Theory] // A12
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABrokenHelperDoesNotAffectTheCall(bool streaming)
    {
        _server.Replies.Enqueue(streaming ? Streamed() : Reply.Json(Message()));
        var client = Raw().WithLogTide(new BrokenClient(), new AiOptions { CaptureContent = true });
        if (streaming) Assert.Equal(7, await Count(client.Messages.CreateStreaming(Ask())));
        else Assert.Equal("msg_1", (await client.Messages.Create(Ask())).ID);
    }

    [Fact] // the original client is left alone
    public async Task TheOriginalClientIsNotChanged()
    {
        var raw = Raw();
        _ = raw.WithLogTide(_server.LogTide);
        _server.Replies.Enqueue(Reply.Json(Message()));
        await raw.Messages.Create(Ask());
        Assert.Empty(raw.Handlers);
        Assert.Empty(await _server.Spans());
    }

    [Fact] // a client with handlers of its own takes ours among them
    public async Task TheHandlerCanBeAddedByHand()
    {
        var raw = Raw().WithOptions(o => o with { Handlers = [new LogTideAnthropicHandler(_server.LogTide)] });
        Assert.Throws<NotSupportedException>(() => raw.WithLogTide(_server.LogTide));
        _server.Replies.Enqueue(Reply.Json(Message()));
        await raw.Messages.Create(Ask());
        AssertChat(await _server.Span());
    }

    private static BetaRunnableTool Tool(Func<string>? result = null) => new()
    {
        Name = "get_order",
        Definition = new BetaTool
        {
            Name = "get_order",
            InputSchema = new() { Properties = new Dictionary<string, JsonElement>() },
        },
        Run = (_, _) => Task.FromResult<BetaToolResultBlockParamContent>(result?.Invoke() ?? "shipped"),
    };

    [Theory] // A06, A15: a tool runner, made in a conversation and read outside it
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecordsEveryRequestOfAToolRunner(bool streaming, bool fails)
    {
        _server.Replies.Enqueue(streaming ? ToolStreamed() : Reply.Json(Message(content: ToolContent, stop: "tool_use")));
        _server.Replies.Enqueue(fails ? BadRequest : streaming ? Streamed() : Reply.Json(Message()));
        var client = Client();

        BetaToolRunner runner;
        Tracing.Span parent;
        using (LogTideScope.Create())
        {
            parent = _server.LogTide.StartSpan("request");
            runner = LogTideAi.WithConversation("conv", () => client.Beta.Messages.ToolRunner(BetaAsk(), [Tool()]));
            _server.LogTide.FinishSpan(parent);
        }

        async Task Run()
        {
            using var other = LogTideScope.Create();
            var otherSpan = _server.LogTide.StartSpan("elsewhere");
            try
            {
                if (streaming)
                    await foreach (var turn in runner.Streaming()) await Count(turn);
                else
                    await runner.RunUntilDoneAsync();
            }
            finally { _server.LogTide.FinishSpan(otherSpan); }
        }

        if (fails) await Assert.ThrowsAnyAsync<AnthropicApiException>(Run);
        else await Run();

        var spans = (await _server.Spans()).Where(s => s.Name.StartsWith("chat")).ToList();
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s =>
        {
            Assert.Equal("conv", s["gen_ai.conversation.id"]);
            Assert.Equal(parent.SpanId, s.ParentSpanId);
        });
        Assert.Equal(fails ? 2 : 1, spans[1].Status);
    }

    [Theory] // A15: message threads
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecordsEveryRequestOfAThread(bool streaming, bool fails)
    {
        _server.Replies.Enqueue(fails ? BadRequest : streaming ? Streamed() : Reply.Json(Message()));
        var client = Client();
        var thread = LogTideAi.WithConversation("conv", () => client.Beta.Messages.Thread(new ThreadCreateParams
        {
            Model = "claude-test",
            MaxTokens = 64,
            Messages = [new BetaUserMessageParam { Content = "hi" }],
        }));

        Task Send() => streaming ? Count(thread.SendStreaming()) : thread.Send();
        if (fails) await Assert.ThrowsAnyAsync<AnthropicApiException>(Send);
        else await Send();

        var span = await _server.Span();
        Assert.Equal("conv", span["gen_ai.conversation.id"]);
        Assert.Equal(fails ? 2 : 1, span.Status);
        if (!fails) AssertChat(span);
    }

    [Fact] // a thread takes the conversation of the send, or else the one it was made in
    public async Task AThreadSendsInTheCurrentConversation()
    {
        _server.Handler = _ => Reply.Json(Message());
        var client = Client();
        var thread = LogTideAi.WithConversation("made", () => client.Beta.Messages.Thread(new ThreadCreateParams
        {
            Model = "claude-test",
            MaxTokens = 64,
            Messages = [new BetaUserMessageParam { Content = "hi" }],
        }));
        await thread.Send();
        thread.Append(new BetaUserMessageParam { Content = "again" });
        await LogTideAi.WithConversation("sent", () => thread.Send());
        var ids = (await _server.Spans()).Select(s => (string)s["gen_ai.conversation.id"]!).ToList();
        Assert.Equal(["made", "sent"], ids);
    }

    [Fact] // A15: the client's own IChatClient, and the typed helpers
    public async Task RecordsTheClientsOwnHelpersOnce()
    {
        _server.Replies.Enqueue(Reply.Json(Message()));
        _server.Replies.Enqueue(Streamed());
        _server.Replies.Enqueue(Streamed());
        var client = Client();
        var chat = client.AsIChatClient("claude-test");
        await chat.GetResponseAsync("hi");
        await foreach (var _ in chat.GetStreamingResponseAsync("hi")) { }
        await client.Messages.CreateStreaming(Ask()).Aggregate();
        var spans = await _server.Spans();
        Assert.Equal(3, spans.Count);
        Assert.All(spans, AssertChat);
    }

    [Theory] // the client emits spans of its own: turned off on the wrapped client, so nothing is counted twice
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task TheCallIsNotCountedTwice(bool keep, int expected)
    {
        var theirs = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name.StartsWith("com.anthropic"),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => theirs++,
        };
        ActivitySource.AddActivityListener(listener);
        _server.Replies.Enqueue(Reply.Json(Message()));
        await Raw().WithLogTide(_server.LogTide, keepClientTelemetry: keep).Messages.Create(Ask());
        Assert.Equal(expected, theirs);
        await _server.Span();
    }
}
