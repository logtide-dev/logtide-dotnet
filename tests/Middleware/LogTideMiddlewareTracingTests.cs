using LogTide.SDK.Core;
using LogTide.SDK.Middleware;
using LogTide.SDK.Models;
using LogTide.SDK.Tests.Helpers;
using LogTide.SDK.Tracing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Xunit;

namespace LogTide.SDK.Tests.Middleware;

public class LogTideMiddlewareTracingTests
{
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    private static (LogTideClient client, FakeTransport fake) CreateClient(Action<ClientOptions>? configure = null)
    {
        var opts = new ClientOptions { ApiUrl = "http://localhost", ApiKey = "k", FlushIntervalMs = 60000 };
        configure?.Invoke(opts);
        var fake = new FakeTransport();
        return (new LogTideClient(opts, fake, fake), fake);
    }

    private static DefaultHttpContext Ctx(string method, string path, string? traceparent = null,
        string? tracestate = null, string? route = null, string? pathBase = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        if (pathBase != null) ctx.Request.PathBase = pathBase;
        if (traceparent != null) ctx.Request.Headers["traceparent"] = traceparent;
        if (tracestate != null) ctx.Request.Headers["tracestate"] = tracestate;
        if (route != null)
        {
            ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route),
                0, new EndpointMetadataCollection(), "test"));
        }
        return ctx;
    }

    private static async Task<List<Span>> Run(LogTideClient client, FakeTransport fake, HttpContext ctx,
        RequestDelegate next, bool throws = false)
    {
        var mw = new LogTideMiddleware(next, new LogTideMiddlewareOptions { ServiceName = "svc" }, client);
        try { await mw.InvokeAsync(ctx); }
        catch when (throws) { }
        await client.FlushAsync();
        return fake.SpanBatches.SelectMany(b => b).ToList();
    }

    [Fact]
    public async Task ServerSpanIsNamedWithTheRouteTemplateNotTheRawPath()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/users/42", route: "users/{id}");
        var spans = await Run(client, fake, ctx, c => { c.Response.StatusCode = 200; return Task.CompletedTask; });

        var span = Assert.Single(spans);
        Assert.Equal("GET /users/{id}", span.Name);
        Assert.Equal("/users/{id}", span.Attributes["http.route"]);
        Assert.Equal("/users/42", span.Attributes["http.target"]);
        Assert.Equal("GET", span.Attributes["http.method"]);
        Assert.Equal(200, span.Attributes["http.status_code"]);
        Assert.Equal(SpanKind.Server, span.Kind);
    }

    [Fact]
    public async Task RouteIncludesThePathBase()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/users/42", route: "users/{id}", pathBase: "/api");
        var spans = await Run(client, fake, ctx, _ => Task.CompletedTask);
        Assert.Equal("GET /api/users/{id}", spans[0].Name);
        Assert.Equal("/api/users/{id}", spans[0].Attributes["http.route"]);
    }

    [Fact]
    public async Task WithoutARouteTheNameIsJustTheMethod()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/some/unknown/42");
        var spans = await Run(client, fake, ctx, c => { c.Response.StatusCode = 404; return Task.CompletedTask; });
        Assert.Equal("GET", spans[0].Name);
        Assert.False(spans[0].Attributes.ContainsKey("http.route"));
        Assert.Equal("/some/unknown/42", spans[0].Attributes["http.target"]);
    }

    [Fact]
    public async Task InboundTraceparentBecomesTheParentAndIsNotReminted()
    {
        var (client, fake) = CreateClient(o => o.TracesSampleRate = 0.0);
        var ctx = Ctx("GET", "/x", $"00-{TraceId}-00f067aa0ba902b7-01", "vendor=x", "x");
        var spans = await Run(client, fake, ctx, _ => Task.CompletedTask);

        var span = Assert.Single(spans);
        Assert.Equal(TraceId, span.TraceId);
        Assert.Equal("00f067aa0ba902b7", span.ParentSpanId);
        Assert.Equal("vendor=x", span.TraceState);
    }

    private sealed class StartingFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        public readonly List<(Func<object, Task> cb, object state)> Callbacks = new();
        public override void OnStarting(Func<object, Task> callback, object state) => Callbacks.Add((callback, state));
        public async Task FireAsync() { foreach (var (cb, state) in Callbacks) await cb(state); }
    }

    [Fact]
    public async Task InboundUnsampledFlagMeansNoExportButResponseHeaderIsTruthful()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/x", $"00-{TraceId}-00f067aa0ba902b7-00", route: "x");
        var feature = new StartingFeature();
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(feature);
        var spans = await Run(client, fake, ctx, _ => Task.CompletedTask);
        await feature.FireAsync();

        Assert.Empty(spans);
        var header = ctx.Response.Headers["traceparent"].ToString();
        Assert.StartsWith($"00-{TraceId}-", header);
        Assert.EndsWith("-00", header);
    }

    [Fact]
    public async Task ResponseHeaderCarriesTheServerSpanIdWhenSampled()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/x", route: "x");
        var feature = new StartingFeature();
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(feature);
        var spans = await Run(client, fake, ctx, _ => Task.CompletedTask);
        await feature.FireAsync();

        Assert.Equal($"00-{spans[0].TraceId}-{spans[0].SpanId}-01", ctx.Response.Headers["traceparent"].ToString());
    }

    [Fact]
    public async Task WithoutInboundTraceparentTheServerSpanIsARoot()
    {
        var (client, fake) = CreateClient();
        var spans = await Run(client, fake, Ctx("GET", "/x", route: "x"), _ => Task.CompletedTask);
        Assert.Null(spans[0].ParentSpanId);
    }

    [Fact]
    public async Task AllZeroInboundIdsAreIgnored()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/x", "00-" + new string('0', 32) + "-00f067aa0ba902b7-01", route: "x");
        var spans = await Run(client, fake, ctx, _ => Task.CompletedTask);
        Assert.Null(spans[0].ParentSpanId);
        Assert.NotEqual(new string('0', 32), spans[0].TraceId);
    }

    [Fact]
    public async Task EscapingExceptionIsRecordedOnTheSpan()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("POST", "/boom", route: "boom");
        var spans = await Run(client, fake, ctx, _ => throw new InvalidOperationException("kaput"), throws: true);

        var span = Assert.Single(spans);
        Assert.Equal(SpanStatus.Error, span.Status);
        Assert.Equal("kaput", span.StatusMessage);
        var ev = Assert.Single(span.Events, e => e.Name == "exception");
        Assert.Equal("System.InvalidOperationException", ev.Attributes["exception.type"]);
        Assert.Equal("kaput", ev.Attributes["exception.message"]);
        Assert.Contains("kaput", (string)ev.Attributes["exception.stacktrace"]!);
        Assert.Equal("POST /boom", span.Name);
    }

    [Fact]
    public async Task EscapingExceptionReportsStatus500()
    {
        var (client, fake) = CreateClient();
        var spans = await Run(client, fake, Ctx("GET", "/boom", route: "boom"),
            _ => throw new InvalidOperationException("kaput"), throws: true);
        Assert.Equal(500, spans[0].Attributes["http.status_code"]);
    }

    [Fact]
    public async Task BadRequestExceptionIsNotASpanError()
    {
        var (client, fake) = CreateClient();
        var spans = await Run(client, fake, Ctx("POST", "/a", route: "a"),
            _ => throw new BadHttpRequestException("bad body", 400), throws: true);

        Assert.Equal(SpanStatus.Ok, spans[0].Status);
        Assert.Null(spans[0].StatusMessage);
        Assert.Equal(400, spans[0].Attributes["http.status_code"]);
        Assert.Single(spans[0].Events, e => e.Name == "exception");
    }

    [Fact]
    public async Task ClientAbortIsNotASpanError()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/slow", route: "slow");
        ctx.RequestAborted = new CancellationToken(canceled: true);
        var spans = await Run(client, fake, ctx, _ => throw new OperationCanceledException(), throws: true);

        Assert.Equal(SpanStatus.Ok, spans[0].Status);
        Assert.Equal(true, spans[0].Attributes["http.request.aborted"]);
        Assert.Equal(499, spans[0].Attributes["http.status_code"]);
    }

    [Fact]
    public async Task Http5xxIsAnErrorAndOtherStatusesAreUnchanged()
    {
        var (client, fake) = CreateClient();
        var s500 = await Run(client, fake, Ctx("GET", "/a", route: "a"), c => { c.Response.StatusCode = 503; return Task.CompletedTask; });
        Assert.Equal(SpanStatus.Error, s500[0].Status);

        var (c2, f2) = CreateClient();
        var s404 = await Run(c2, f2, Ctx("GET", "/a", route: "a"), c => { c.Response.StatusCode = 404; return Task.CompletedTask; });
        Assert.Equal(SpanStatus.Ok, s404[0].Status);
    }

    [Fact]
    public async Task SpanEndsAndScopeIsRestoredWhenTheClientAborts()
    {
        var (client, fake) = CreateClient();
        var ctx = Ctx("GET", "/slow", route: "slow");
        using var cts = new CancellationTokenSource();
        ctx.RequestAborted = cts.Token;
        var spans = await Run(client, fake, ctx, async c =>
        {
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, c.RequestAborted);
        }, throws: true);

        var span = Assert.Single(spans);
        Assert.True(span.IsFinished);
        Assert.Null(LogTideScope.Current);
    }

    [Fact]
    public async Task LogsWrittenDuringTheRequestCarryTheServerSpanId()
    {
        var (client, fake) = CreateClient();
        var spans = await Run(client, fake, Ctx("GET", "/x", route: "x"), c =>
        {
            client.Info("svc", "in handler");
            return Task.CompletedTask;
        });
        var handlerLog = fake.LogBatches.SelectMany(b => b).First(l => l.Message == "in handler");
        Assert.Equal(spans[0].SpanId, handlerLog.SpanId);
        Assert.Equal(spans[0].TraceId, handlerLog.TraceId);
    }

    [Fact]
    public async Task ClientTracesSampleRateAppliesToRootRequests()
    {
        var (client, fake) = CreateClient(o => o.TracesSampleRate = 0.0);
        var spans = await Run(client, fake, Ctx("GET", "/x", route: "x"), _ => Task.CompletedTask);
        Assert.Empty(spans);
    }

    [Fact]
    public async Task WithTheOpenTelemetryBridgeTheMiddlewareUsesTheActiveActivityInsteadOfASecondSpan()
    {
        var (client, fake) = CreateClient();
        using var source = new System.Diagnostics.ActivitySource("test.mw");
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = s => s.Name == "test.mw",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("GET", System.Diagnostics.ActivityKind.Server)!;
        var ctx = Ctx("GET", "/x", route: "x");
        var feature = new StartingFeature();
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(feature);

        OpenTelemetryBridge.Enabled = true;
        try
        {
            var spans = await Run(client, fake, ctx, c =>
            {
                client.Info("svc", "inside");
                throw new InvalidOperationException("kaput");
            }, throws: true);
            await feature.FireAsync();
            Assert.Empty(spans);
        }
        finally { OpenTelemetryBridge.Enabled = false; }

        var log = fake.LogBatches.SelectMany(b => b).First(l => l.Message == "inside");
        Assert.Equal(activity.SpanId.ToHexString(), log.SpanId);
        Assert.Equal(activity.TraceId.ToHexString(), log.TraceId);
        Assert.Equal($"00-{activity.TraceId.ToHexString()}-{activity.SpanId.ToHexString()}-01",
            ctx.Response.Headers["traceparent"].ToString());
        var ev = Assert.Single(activity.Events, e => e.Name == "exception");
        Assert.Contains(ev.Tags, t => t.Key == "exception.type");
        Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, activity.Status);
    }
}
