using System.ClientModel;
using System.Runtime.CompilerServices;
using Anthropic;
using LogTide.SDK.Anthropic;
using LogTide.SDK.Extensions.AI;
using LogTide.SDK.OpenAI;
using Microsoft.Extensions.AI;
using OpenAI;

namespace LogTide.SDK.AI.Tests;

public sealed class ChatClientTests : IAsyncLifetime
{
    private FakeServer _server = null!;
    public async Task InitializeAsync() => _server = await FakeServer.Start();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    /// <summary>A provider with no client of its own to record.</summary>
    private sealed class OtherProvider : IChatClient
    {
        public Queue<object> Answers { get; } = new();
        public int Calls { get; private set; }

        private ChatResponse Next()
        {
            Calls++;
            var answer = Answers.Count > 0 ? Answers.Dequeue() : Text("MARKER-answer");
            return answer as ChatResponse ?? throw (Exception)answer;
        }

        public static ChatResponse Text(string text) => new(new ChatMessage(ChatRole.Assistant, text))
        {
            ModelId = "other-2",
            ResponseId = "r1",
            FinishReason = ChatFinishReason.Stop,
            Usage = new() { InputTokenCount = 10, OutputTokenCount = 5, CachedInputTokenCount = 4 },
        };

        public static ChatResponse ToolUse() => new(new ChatMessage(ChatRole.Assistant,
            [new FunctionCallContent("c1", "get_order", new Dictionary<string, object?> { ["id"] = "MARKER-args" })]))
        {
            FinishReason = ChatFinishReason.ToolCalls,
        };

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => Task.FromResult(Next());

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var update in Next().ToChatResponseUpdates())
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return update;
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("ollama", null, "other-1") : null;

        public void Dispose() { }
    }

    private static async Task<int> Count<T>(IAsyncEnumerable<T> source)
    {
        var count = 0;
        await foreach (var _ in source) count++;
        return count;
    }

    private static void AssertChat(ExportedSpan span)
    {
        Assert.Equal("chat other-1", span.Name);
        Assert.Equal("ollama", span["gen_ai.provider.name"]);
        Assert.Equal("other-2", span["gen_ai.response.model"]);
        Assert.Equal("r1", span["gen_ai.response.id"]);
        Assert.Equal("stop", span["gen_ai.response.finish_reasons"]);
        Assert.Equal(10, span.Input);
        Assert.Equal(5, span.Output);
        Assert.Equal(4, span.CacheRead);
    }

    [Theory] // A01, A02, A08
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsACall(bool streaming)
    {
        var chat = new OtherProvider().WithLogTide(_server.LogTide);
        var messages = new[] { new ChatMessage(ChatRole.User, "MARKER-prompt") };
        var options = new ChatOptions { Instructions = "MARKER-system" };
        if (streaming) await Count(chat.GetStreamingResponseAsync(messages, options));
        else await chat.GetResponseAsync(messages, options);
        AssertChat(await _server.Span());
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // A09
    public async Task RecordsContentWithoutFiles()
    {
        var chat = new OtherProvider().WithLogTide(_server.LogTide, new AiOptions { CaptureContent = true });
        await chat.GetResponseAsync(
        [
            new ChatMessage(ChatRole.User,
            [
                new TextContent("look"),
                new DataContent(new byte[30], "image/png"),
                new UriContent("https://secret.example/a", "audio/wav"),
            ]),
            new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "f", new Dictionary<string, object?> { ["a"] = 1 })]),
            new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent("c1", new List<AIContent> { new TextContent("done"), new UriContent("https://secret.example/b", "image/png") })]),
            new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent("c2", new { file = new DataContent(new byte[3], "application/pdf"), link = new Uri("https://secret.example/c") })]),
        ], new ChatOptions { Instructions = "be brief" });

        var span = await _server.Span();
        var input = (string)span["gen_ai.input.messages"]!;
        Assert.DoesNotContain("secret.example", input);
        Assert.Contains("""{"type":"blob","modality":"image","mime_type":"image/png","size":30}""", input);
        Assert.Contains("""{"type":"uri","modality":"audio"}""", input);
        Assert.Contains("""{"type":"tool_call","id":"c1","name":"f","arguments":{"a":1}}""", input);
        Assert.Contains("done", input);
        Assert.Contains("MARKER-answer", (string)span["gen_ai.output.messages"]!);
        Assert.Equal("""[{"type":"text","content":"be brief"}]""", span["gen_ai.system_instructions"]);
    }

    [Theory] // A03
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAbandonedOrCancelledStreamIsNotAnError(bool cancel)
    {
        var chat = new OtherProvider().WithLogTide(_server.LogTide);
        using var cts = new CancellationTokenSource();
        try
        {
            await foreach (var _ in chat.GetStreamingResponseAsync("hi", cancellationToken: cts.Token))
            {
                if (!cancel) break;
                cts.Cancel();
            }
        }
        catch (OperationCanceledException) { }
        Assert.Equal(1, (await _server.Span()).Status);
    }

    [Theory] // A04, A05
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnErrorReachesTheCaller(bool streaming)
    {
        var provider = new OtherProvider();
        var thrown = new InvalidOperationException("MARKER");
        provider.Answers.Enqueue(thrown);
        var chat = provider.WithLogTide(_server.LogTide);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            streaming ? Count(chat.GetStreamingResponseAsync("hi")) : chat.GetResponseAsync("hi"));
        Assert.Same(thrown, error);
        var span = await _server.Span();
        Assert.Equal("InvalidOperationException", span["error.type"]);
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact] // A10, also a stream read outside its conversation
    public async Task TheConversationIsThatOfTheCall()
    {
        var chat = new OtherProvider().WithLogTide(_server.LogTide);
        var later = LogTideAi.WithConversation("lazy", () => chat.GetStreamingResponseAsync("hi"));
        await LogTideAi.WithConversation("plain", () => chat.GetResponseAsync("hi"));
        await chat.GetResponseAsync("hi", new ChatOptions { ConversationId = "of-the-provider" });
        await Count(later);
        var ids = (await _server.Spans()).Select(s => (string)s["gen_ai.conversation.id"]!).Order().ToList();
        Assert.Equal(["lazy", "of-the-provider", "plain"], ids);
    }

    [Fact] // A11, A12
    public async Task WithoutAClientOrWithABrokenOneTheCallIsUntouched()
    {
        var provider = new OtherProvider();
        Assert.Same(provider, provider.WithLogTide(null));
        var chat = provider.WithLogTide(new BrokenClient(), new AiOptions { CaptureContent = true });
        Assert.Equal("MARKER-answer", (await chat.GetResponseAsync("hi")).Text);
        Assert.NotEqual(0, await Count(chat.GetStreamingResponseAsync("hi")));
    }

    [Theory] // A06, A15: the function invocation loop of Microsoft.Extensions.AI
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecordsEveryRequestOfAFunctionLoop(bool streaming, bool fails)
    {
        var provider = new OtherProvider();
        provider.Answers.Enqueue(OtherProvider.ToolUse());
        provider.Answers.Enqueue(fails ? new InvalidOperationException("no") : OtherProvider.Text("done"));
        var chat = new ChatClientBuilder(provider.WithLogTide(_server.LogTide)).UseFunctionInvocation().Build();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string id) => "shipped", "get_order")] };

        Task Run() => LogTideAi.WithConversation("conv", () => streaming
            ? (Task)Count(chat.GetStreamingResponseAsync("hi", options))
            : chat.GetResponseAsync("hi", options));
        if (fails) await Assert.ThrowsAsync<InvalidOperationException>(Run);
        else await Run();

        var spans = await _server.Spans();
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s => Assert.Equal("conv", s["gen_ai.conversation.id"]));
        Assert.Equal(fails ? 2 : 1, spans[1].Status);
    }

    [Fact] // on both sides of the loop: still one span per request, and the context of the call
    public async Task AddedTwiceItCountsOnce()
    {
        var provider = new OtherProvider();
        provider.Answers.Enqueue(OtherProvider.ToolUse());
        var chat = new ChatClientBuilder(provider.WithLogTide(_server.LogTide))
            .Use(inner => inner.WithLogTide(_server.LogTide))
            .UseFunctionInvocation()
            .Build();
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string id) => "shipped", "get_order")] };
        var later = LogTideAi.WithConversation("conv", () => chat.GetStreamingResponseAsync("hi", options));
        await Count(later);
        var spans = await _server.Spans();
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s => Assert.Equal("conv", s["gen_ai.conversation.id"]));
    }

    [Theory] // over a client that is recorded already, the request is counted once
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OverARecordedClientItStepsAside(bool anthropic, bool streaming)
    {
        _server.Replies.Enqueue(Reply.Json("""{"error":{"message":"x","type":"invalid_request_error"},"type":"error"}""", 400));
        IChatClient inner = anthropic
            ? new AnthropicClient(new global::Anthropic.Core.ClientOptions { ApiKey = "k", BaseUrl = _server.Url, MaxRetries = 0 })
                .WithLogTide(_server.LogTide).AsIChatClient("claude-test", 64)
            : new LogTideOpenAIClient(_server.LogTide, new ApiKeyCredential("k"),
                new OpenAIClientOptions { Endpoint = new Uri(_server.Url + "/v1") }).GetChatClient("gpt-test").AsIChatClient();
        var chat = inner.WithLogTide(_server.LogTide);
        var later = LogTideAi.WithConversation("conv", () => streaming
            ? (object)chat.GetStreamingResponseAsync("hi")
            : chat.GetResponseAsync("hi"));
        await Assert.ThrowsAnyAsync<Exception>(() =>
            later is Task task ? task : Count((IAsyncEnumerable<ChatResponseUpdate>)later));
        var span = await _server.Span();
        Assert.Equal(anthropic ? "anthropic" : "openai", span["gen_ai.provider.name"]);
        Assert.Equal("conv", span["gen_ai.conversation.id"]);
        Assert.Equal(400L, span["http.response.status_code"]);
    }
}
