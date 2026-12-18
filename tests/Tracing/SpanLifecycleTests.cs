using System.Diagnostics;
using LogTide.SDK.Core;
using LogTide.SDK.Models;
using LogTide.SDK.Tests.Helpers;
using LogTide.SDK.Tracing;
using Xunit;

namespace LogTide.SDK.Tests.Tracing;

public class SpanLifecycleTests
{
    private static (LogTideClient client, FakeTransport fake) Create(Action<ClientOptions>? configure = null)
    {
        var opts = new ClientOptions { ApiUrl = "http://localhost", ApiKey = "k", FlushIntervalMs = 60000 };
        configure?.Invoke(opts);
        var fake = new FakeTransport();
        return (new LogTideClient(opts, fake, fake), fake);
    }

    private static async Task<List<Span>> Exported(LogTideClient client, FakeTransport fake)
    {
        await client.FlushAsync();
        return fake.SpanBatches.SelectMany(b => b).ToList();
    }

    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    [Fact]
    public async Task FinishingASpanRestoresThePreviousActiveSpan()
    {
        var (client, fake) = Create();
        using var scope = LogTideScope.Create(TraceId);
        var outer = client.StartSpan("outer");
        var inner = client.StartSpan("inner");
        Assert.Equal(outer.SpanId, inner.ParentSpanId);
        Assert.Equal(inner.SpanId, scope.SpanId);

        client.FinishSpan(inner);
        Assert.Equal(outer.SpanId, scope.SpanId);
        client.FinishSpan(outer);
        Assert.Null(scope.SpanId);
        Assert.Equal(2, (await Exported(client, fake)).Count);
    }

    [Fact]
    public void FinishingOutOfOrderNeverLeavesAFinishedSpanActive()
    {
        var (client, _) = Create();
        using var scope = LogTideScope.Create(TraceId);
        var a = client.StartSpan("a");
        var b = client.StartSpan("b");
        client.FinishSpan(a);
        Assert.Equal(b.SpanId, scope.SpanId);
        client.FinishSpan(b);
        Assert.Null(scope.SpanId);
    }

    [Fact]
    public void ExplicitParentWins()
    {
        var (client, _) = Create();
        using var scope = LogTideScope.Create(TraceId);
        var s = client.StartSpan("x", "00f067aa0ba902b7");
        Assert.Equal("00f067aa0ba902b7", s.ParentSpanId);
    }

    [Fact]
    public void KindAttributesAndLinksCanBeSetAtStart()
    {
        var (client, _) = Create();
        using var scope = LogTideScope.Create(TraceId);
        var s = client.StartSpan("send", new SpanOptions
        {
            Kind = SpanKind.Producer,
            Attributes = new() { ["queue"] = "q" },
            Links = new() { new SpanLink("22222222222222222222222222222222", "3333333333333333") }
        });
        Assert.Equal(SpanKind.Producer, s.Kind);
        Assert.Equal("q", s.Attributes["queue"]);
        Assert.Equal("3333333333333333", s.Links[0].SpanId);
    }

    [Fact]
    public void ManualSpansDefaultToInternal()
    {
        var (client, _) = Create();
        Assert.Equal(SpanKind.Internal, client.StartSpan("x").Kind);
    }

    [Fact]
    public async Task RecordExceptionAddsEventAndErrorStatusThatFinishKeeps()
    {
        var (client, fake) = Create();
        var span = client.StartSpan("work");
        try { throw new InvalidOperationException("nope"); }
        catch (Exception ex) { span.RecordException(ex); }
        client.FinishSpan(span);

        var exported = (await Exported(client, fake)).Single();
        Assert.Equal(SpanStatus.Error, exported.Status);
        Assert.Equal("nope", exported.StatusMessage);
        var ev = exported.Events.Single(e => e.Name == "exception");
        Assert.Equal("System.InvalidOperationException", ev.Attributes["exception.type"]);
        Assert.Equal("nope", ev.Attributes["exception.message"]);
        Assert.Contains("InvalidOperationException", (string)ev.Attributes["exception.stacktrace"]!);
    }

    [Fact]
    public void SpansWithoutAScopeEachGetTheirOwnTraceAndLeaveNoScopeBehind()
    {
        var (client, _) = Create();
        Assert.Null(LogTideScope.Current);
        var job1 = client.StartSpan("job");
        var child = client.StartSpan("step");
        Assert.Equal(job1.TraceId, child.TraceId);
        Assert.Equal(job1.SpanId, child.ParentSpanId);
        client.FinishSpan(child);
        client.FinishSpan(job1);
        Assert.Null(LogTideScope.Current);

        var job2 = client.StartSpan("job");
        Assert.NotEqual(job1.TraceId, job2.TraceId);
        Assert.Null(job2.ParentSpanId);
        client.FinishSpan(job2);
    }

    [Fact]
    public void ExplicitTraceIdJoinsThatTrace()
    {
        var (client, _) = Create();
        var s = client.StartSpan("job", new SpanOptions { TraceId = TraceId });
        Assert.Equal(TraceId, s.TraceId);
        client.FinishSpan(s);
    }

    [Fact]
    public async Task RootSamplingFollowsTracesSampleRate()
    {
        var (client, fake) = Create(o => o.TracesSampleRate = 0.0);
        using var scope = LogTideScope.Create(TraceId);
        var root = client.StartSpan("root");
        var child = client.StartSpan("child");
        Assert.False(root.Sampled);
        Assert.False(child.Sampled);
        client.FinishSpan(child);
        client.FinishSpan(root);
        Assert.Empty(await Exported(client, fake));
    }

    [Fact]
    public async Task SampledRootCarriesThresholdTraceStateAndChildrenInheritIt()
    {
        var (client, fake) = Create(o => o.TracesSampleRate = 0.5);
        using var scope = LogTideScope.Create("4bf92f3577b34da6a3ffffffffffffff");
        var root = client.StartSpan("root");
        var child = client.StartSpan("child");
        client.FinishSpan(child);
        client.FinishSpan(root);

        var spans = await Exported(client, fake);
        Assert.Equal(2, spans.Count);
        Assert.All(spans, s => Assert.Equal("ot=th:8", s.TraceState));
    }

    [Fact]
    public async Task RateBelowOneDropsRootsBelowTheThreshold()
    {
        var (client, fake) = Create(o => o.TracesSampleRate = 0.5);
        using var scope = LogTideScope.Create("4bf92f3577b34da6a37fffffffffffff");
        client.FinishSpan(client.StartSpan("root"));
        Assert.Empty(await Exported(client, fake));
    }

    [Fact]
    public async Task InboundDecisionBeatsTheLocalRate()
    {
        var (client, fake) = Create(o => o.TracesSampleRate = 0.0);
        using var scope = LogTideScope.Create(TraceId);
        var kept = client.StartSpan("in", new SpanOptions
        {
            Kind = SpanKind.Server, ParentSpanId = "00f067aa0ba902b7", Sampled = true, TraceState = "vendor=x"
        });
        client.FinishSpan(kept);
        var spans = await Exported(client, fake);
        Assert.Single(spans);
        Assert.Equal("vendor=x", spans[0].TraceState);

        var (c2, f2) = Create(o => o.TracesSampleRate = 1.0);
        using var scope2 = LogTideScope.Create(TraceId);
        var dropped = c2.StartSpan("in", new SpanOptions { ParentSpanId = "00f067aa0ba902b7", Sampled = false });
        c2.FinishSpan(dropped);
        Assert.Empty(await Exported(c2, f2));
    }

    [Fact]
    public void ABrokenSpanOptionNeverThrowsToTheCaller()
    {
        var (client, _) = Create();
        var s = client.StartSpan("x", new SpanOptions { Links = new() { null! } });
        client.FinishSpan(s);
        client.FinishSpan(s);
    }

    [Fact]
    public async Task LogsInsideASpanCarryItsIds()
    {
        var (client, fake) = Create();
        using var scope = LogTideScope.Create(TraceId);
        var span = client.StartSpan("work");
        client.Info("svc", "inside");
        client.FinishSpan(span);
        client.Info("svc", "after");
        await client.FlushAsync();
        Assert.Equal(span.SpanId, fake.LogBatches[0][0].SpanId);
        Assert.Null(fake.LogBatches[0][1].SpanId);
    }

    [Fact]
    public async Task LogsCarryTheActiveActivityWhenThereIsNoSdkSpan()
    {
        var (client, fake) = Create();
        using var source = new ActivitySource("test.logs");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "test.logs",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var activity = source.StartActivity("otel-span")!;
        client.Info("svc", "from otel");
        await client.FlushAsync();
        var entry = fake.LogBatches[0][0];
        Assert.Equal(activity.TraceId.ToHexString(), entry.TraceId);
        Assert.Equal(activity.SpanId.ToHexString(), entry.SpanId);
    }
}
