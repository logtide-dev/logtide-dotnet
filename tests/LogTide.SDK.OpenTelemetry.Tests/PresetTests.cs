using System.Diagnostics;
using System.Net;
using LogTide.SDK.OpenTelemetry;
using LogTide.SDK.Tracing;
using OpenTelemetry.Trace;
using Xunit;

namespace LogTide.SDK.OpenTelemetry.Tests;

public class SamplerTests
{
    private static SamplingParameters Root(string traceIdHex) => new(
        default, ActivityTraceId.CreateFromString(traceIdHex), "op", ActivityKind.Server, null, null);

    private static SamplingParameters WithParent(ActivityTraceFlags flags) => new(
        new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), flags, null, true),
        ActivityTraceId.CreateRandom(), "op", ActivityKind.Server, null, null);

    [Fact]
    public void RateOneKeepsRootsWithoutTraceState()
    {
        var r = new LogTideSampler(1.0).ShouldSample(Root("4bf92f3577b34da6a3ce929d0e0e4736"));
        Assert.Equal(SamplingDecision.RecordAndSample, r.Decision);
        Assert.Null(r.TraceStateString);
    }

    [Fact]
    public void RateZeroDropsRoots()
        => Assert.Equal(SamplingDecision.Drop,
            new LogTideSampler(0.0).ShouldSample(Root("4bf92f3577b34da6a3ffffffffffffff")).Decision);

    [Fact]
    public void RootsAreDecidedByTheTraceIdThreshold()
    {
        var sampler = new LogTideSampler(0.5);
        Assert.Equal(SamplingDecision.Drop, sampler.ShouldSample(Root("4bf92f3577b34da6a37fffffffffffff")).Decision);
        var kept = sampler.ShouldSample(Root("4bf92f3577b34da6a380000000000000"));
        Assert.Equal(SamplingDecision.RecordAndSample, kept.Decision);
        Assert.Equal("ot=th:8", kept.TraceStateString);
    }

    [Fact]
    public void ChildrenFollowTheParentWhateverTheRate()
    {
        var sampler = new LogTideSampler(0.0);
        Assert.Equal(SamplingDecision.RecordAndSample, sampler.ShouldSample(WithParent(ActivityTraceFlags.Recorded)).Decision);
        Assert.Equal(SamplingDecision.Drop, new LogTideSampler(1.0).ShouldSample(WithParent(ActivityTraceFlags.None)).Decision);
    }

    [Fact]
    public void RejectsRatesOutsideZeroToOne()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogTideSampler(1.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LogTideSampler(-0.1));
    }
}

public class ConfigureTracingTests
{
    [Fact]
    public void RequiresAKeyAndUrlOrDsn()
    {
        Assert.Throws<ArgumentException>(() => LogTideOpenTelemetry.ConfigureTracing(o => o.ServiceName = "svc"));
        Assert.Throws<ArgumentException>(() => LogTideOpenTelemetry.ConfigureTracing(o =>
        {
            o.ApiUrl = "http://localhost:1";
            o.ServiceName = "svc";
        }));
    }

    [Fact]
    public void RequiresAServiceName()
        => Assert.Throws<ArgumentException>(() => LogTideOpenTelemetry.ConfigureTracing(o => o.Dsn = "http://lp_key@localhost:1"));

    [Fact]
    public void RejectsASampleRateOutsideZeroToOne()
        => Assert.Throws<ArgumentOutOfRangeException>(() => LogTideOpenTelemetry.ConfigureTracing(o =>
        {
            o.Dsn = "http://lp_key@localhost:1";
            o.ServiceName = "svc";
            o.TracesSampleRate = 2;
        }));

    [Theory]
    [InlineData("", "/v1/otlp/traces")]
    [InlineData("/logtide", "/logtide/v1/otlp/traces")]
    [InlineData("/logtide/api/v1/ingest", "/logtide/v1/otlp/traces")]
    public async Task ExportsToTheLogTideEndpointWithTheApiKeyAndSwitchesTheBridge(string prefix, string expected)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var received = new TaskCompletionSource<(string path, string? key, string? type, string body)>();
        _ = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            using var ms = new MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(ms);
            received.TrySetResult((ctx.Request.Url!.AbsolutePath, ctx.Request.Headers["X-API-Key"],
                ctx.Request.ContentType, System.Text.Encoding.Latin1.GetString(ms.ToArray())));
            ctx.Response.StatusCode = 200;
            ctx.Response.Close();
        });

        using var source = new ActivitySource("test.preset");
        var provider = LogTideOpenTelemetry.ConfigureTracing(o =>
        {
            o.Dsn = $"http://lp_secret@localhost:{port}{prefix}";
            o.ServiceName = "svc";
            o.Environment = "test";
            o.Release = "1.0.0";
            o.InstrumentAspNetCore = false;
            o.InstrumentHttpClient = false;
            o.AddSource("test.preset");
        });
        Assert.True(OpenTelemetryBridge.Enabled);

        using (var a = source.StartActivity("work", ActivityKind.Internal))
            Assert.NotNull(a);
        Assert.True(provider.ForceFlush(5000));

        var (path, key, type, body) = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expected, path);
        Assert.Equal("lp_secret", key);
        Assert.Contains("protobuf", type);
        Assert.Contains("host.name", body);
        Assert.Contains(Environment.MachineName, body);

        provider.Dispose();
        Assert.False(OpenTelemetryBridge.Enabled);
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
