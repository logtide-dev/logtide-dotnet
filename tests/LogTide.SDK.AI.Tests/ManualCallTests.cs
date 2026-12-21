using System.Diagnostics;
using System.Text.Json;
using LogTide.SDK.Core;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.AI.Tests;

public sealed class ManualCallTests : IAsyncLifetime
{
    private FakeServer _server = null!;
    public async Task InitializeAsync() => _server = await FakeServer.Start();
    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact] // A14
    public async Task RecordsEverythingGivenByHand()
    {
        using (var call = _server.LogTide.StartAiCall(new AiCallInfo { Provider = "mistral", Model = "mistral-large" }))
        {
            call.RecordResponse(new AiResponse { Model = "mistral-large-2", Id = "r1", FinishReasons = ["stop"] });
            call.RecordUsage(new AiUsage { InputTokens = 10, OutputTokens = 3, CacheReadInputTokens = 4, CacheWriteInputTokens = 2 });
            call.End();
            call.End();
        }

        var span = await _server.Span();
        Assert.Equal("chat mistral-large", span.Name);
        Assert.Equal((int)SpanKind.Client, span.Kind);
        Assert.Equal("chat", span["gen_ai.operation.name"]);
        Assert.Equal("mistral", span["gen_ai.provider.name"]);
        Assert.Equal("mistral-large", span["gen_ai.request.model"]);
        Assert.Equal("mistral-large-2", span["gen_ai.response.model"]);
        Assert.Equal("r1", span["gen_ai.response.id"]);
        Assert.Equal("stop", span["gen_ai.response.finish_reasons"]);
        Assert.Equal(10, span.Input);
        Assert.Equal(3, span.Output);
        Assert.Equal(4, span.CacheRead);
        Assert.Equal(2, span.CacheWrite);
        Assert.DoesNotContain("gen_ai.usage.cache_creation.input_tokens", span.Attributes.Keys);
        Assert.Null(span["gen_ai.conversation.id"]);
    }

    [Fact]
    public async Task ValuesNotGivenAreLeftOut()
    {
        using (var call = _server.LogTide.StartAiCall(new AiCallInfo()))
            call.RecordUsage(new AiUsage { OutputTokens = 1 });
        var span = await _server.Span();
        Assert.Equal("chat", span.Name);
        Assert.Null(span.Input);
        Assert.DoesNotContain("gen_ai.request.model", span.Attributes.Keys);
    }

    [Fact] // tool executions, content off then on
    public async Task RecordsAToolExecution()
    {
        foreach (var capture in new[] { false, true })
        {
            using var call = _server.LogTide.StartAiCall(new AiCallInfo
            {
                Operation = "execute_tool", ToolName = "get_order", CaptureContent = capture,
                ToolArguments = """{"id":"SECRET-1"}""",
            });
            call.RecordResponse(new AiResponse { ToolResult = new { status = "SECRET-2", raw = new byte[30] } });
        }

        var spans = await _server.Spans();
        Assert.All(spans, s =>
        {
            Assert.Equal("execute_tool get_order", s.Name);
            Assert.Equal((int)SpanKind.Internal, s.Kind);
            Assert.Equal("get_order", s["gen_ai.tool.name"]);
        });
        Assert.DoesNotContain("gen_ai.tool.call.arguments", spans[0].Attributes.Keys);
        Assert.Equal("""{"id":"SECRET-1"}""", spans[1]["gen_ai.tool.call.arguments"]);
        Assert.Equal("""{"status":"SECRET-2","raw":{"type":"blob","modality":"file","size":30}}""", spans[1]["gen_ai.tool.call.result"]);
    }

    [Fact] // A05 and A08 by hand
    public async Task AnErrorWithContentOffCarriesTypeAndStatusOnly()
    {
        using (var call = _server.LogTide.StartAiCall(new AiCallInfo { Model = "m" }))
            call.RecordError(new HttpRequestException("MARKER quoted prompt", null, System.Net.HttpStatusCode.BadRequest));

        var span = await _server.Span();
        Assert.Equal(2, span.Status);
        Assert.Equal("HttpRequestException", span["error.type"]);
        Assert.Equal(400L, span["http.response.status_code"]);
        Assert.Contains("exception.type", Assert.Single(span.Events));
        Assert.DoesNotContain("MARKER", await _server.Export());
    }

    [Fact]
    public async Task AnErrorWithContentOnCarriesTheMessage()
    {
        using (var call = _server.LogTide.StartAiCall(new AiCallInfo { CaptureContent = true }))
            call.RecordError(new InvalidOperationException("MARKER"));
        Assert.Contains("MARKER", Assert.Single((await _server.Span()).Events));
    }

    [Fact] // A10
    public async Task ConversationIdFollowsConcurrentCalls()
    {
        async Task Call(string id)
        {
            await Task.Delay(Random.Shared.Next(20));
            using var call = _server.LogTide.StartAiCall(new AiCallInfo { Model = id });
        }

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            LogTideAi.WithConversation($"c{i}", () => Call($"c{i}"))));
        LogTideAi.WithConversation("outer", () =>
        {
            using var call = _server.LogTide.StartAiCall(new AiCallInfo { Model = "given", ConversationId = "given" });
        });

        var spans = await _server.Spans();
        Assert.Equal(21, spans.Count);
        Assert.All(spans, s => Assert.Equal(s["gen_ai.request.model"], s["gen_ai.conversation.id"]));
        Assert.Null(LogTideAi.CurrentConversationId);
    }

    [Fact] // A11
    public void WithoutAClientNothingHappens()
    {
        ILogTideClient? none = null;
        using var call = none.StartAiCall(new AiCallInfo { Model = "m" });
        call.RecordUsage(new AiUsage { InputTokens = 1 });
        call.RecordResponse(new AiResponse { Model = "m" });
        call.RecordError(new Exception());
        call.End();
    }

    [Fact] // A12
    public void ABrokenClientNeverThrows()
    {
        using var call = new BrokenClient().StartAiCall(new AiCallInfo { Model = "m", CaptureContent = true });
        call.RecordResponse(new AiResponse { ToolResult = new Cyclic() });
        call.RecordError(new Exception());
        call.End();
    }

    [Fact]
    public async Task IsAChildOfTheActiveSpanAndDoesNotTakeItsPlace()
    {
        using var scope = LogTideScope.Create();
        var parent = _server.LogTide.StartSpan("request");
        var first = _server.LogTide.StartAiCall(new AiCallInfo { Model = "a" });
        Assert.Equal(parent.SpanId, scope.SpanId);
        var second = _server.LogTide.StartAiCall(new AiCallInfo { Model = "b" });
        first.End();
        second.End();
        _server.LogTide.FinishSpan(parent);

        var spans = await _server.Spans();
        Assert.All(spans.Where(s => s.Name != "request"), s =>
        {
            Assert.Equal(parent.SpanId, s.ParentSpanId);
            Assert.Equal(parent.TraceId, s.TraceId);
        });
    }

    [Fact]
    public async Task EachCallWithoutASpanIsItsOwnTrace()
    {
        _server.LogTide.StartAiCall(new AiCallInfo()).End();
        _server.LogTide.StartAiCall(new AiCallInfo()).End();
        Assert.Null(LogTideScope.Current);
        var spans = await _server.Spans();
        Assert.NotEqual(spans[0].TraceId, spans[1].TraceId);
        Assert.All(spans, s => Assert.Null(s.ParentSpanId));
    }

    [Fact]
    public async Task ARecordedActivityIsTheParentAndAnUnrecordedOneIsNot()
    {
        using (var unrecorded = new Activity("local").Start())
            _server.LogTide.StartAiCall(new AiCallInfo { Model = "a" }).End();

        using var source = new ActivitySource("ai-tests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "ai-tests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("external")!;
        _server.LogTide.StartAiCall(new AiCallInfo { Model = "b" }).End();

        var spans = await _server.Spans();
        Assert.Null(spans[0].ParentSpanId);
        Assert.Equal(activity.SpanId.ToHexString(), spans[1].ParentSpanId);
        Assert.Equal(activity.TraceId.ToHexString(), spans[1].TraceId);
    }

    [Fact]
    public async Task AtMostAThousandCallsStayOpen()
    {
        var calls = Enumerable.Range(0, 1001)
            .Select(i => _server.LogTide.StartAiCall(new AiCallInfo { Model = $"m{i}" })).ToList();
        foreach (var call in calls) call.End();
        var spans = await _server.Spans();
        Assert.Equal(1000, spans.Count);
        Assert.DoesNotContain(spans, s => s.Name == "chat m0");
    }

    [Fact] // A09 and the size limit
    public async Task ContentKeepsValidJsonUnderTheLimitAndDropsTheOldestFirst()
    {
        var messages = Enumerable.Range(0, 40)
            .Select(i => new AiMessage("user", AiPart.Text($"m{i} " + new string('x', 500)))).ToList();
        _server.LogTide.StartAiCall(new AiCallInfo
        {
            CaptureContent = true,
            InputMessages = messages,
            SystemInstructions = [AiPart.Text(new string('y', 30_000))],
        }).End();

        var span = await _server.Span();
        var input = (string)span["gen_ai.input.messages"]!;
        var system = (string)span["gen_ai.system_instructions"]!;
        Assert.True(input.Length <= 10_240);
        Assert.True(system.Length <= 10_240);
        using var doc = JsonDocument.Parse(input);
        using var _ = JsonDocument.Parse(system);
        Assert.Equal("system", doc.RootElement[0].GetProperty("role").GetString());
        Assert.Contains("earlier messages omitted", input);
        Assert.Contains("m39 ", input);
        Assert.DoesNotContain("m0 ", input);
    }

    [Fact]
    public async Task FilesAndLinksAreRemovedAtAnyDepthButUrlsInTextStay()
    {
        var result = new Dictionary<string, object?>
        {
            ["note"] = "see https://kept.example/page",
            ["items"] = new object[]
            {
                new { type = "image_url", image_url = new { url = "https://secret.example/a.png" } },
                new { nested = new { type = "document", source = new { type = "url", url = "https://secret.example/b" } } },
                new { data = "data:image/png;base64,QUJDREVG" },
                new { link = new Uri("https://secret.example/c") },
            },
        };
        _server.LogTide.StartAiCall(new AiCallInfo
        {
            CaptureContent = true,
            InputMessages = [new AiMessage("tool", AiPart.ToolCallResponse("t1", result))],
        }).End();

        var input = (string)(await _server.Span())["gen_ai.input.messages"]!;
        Assert.Contains("https://kept.example/page", input);
        Assert.DoesNotContain("secret.example", input);
        Assert.DoesNotContain("QUJDREVG", input);
        Assert.Contains("\"size\":6", input);
    }

    private sealed class Cyclic
    {
        public Cyclic Self => this;
    }
}
