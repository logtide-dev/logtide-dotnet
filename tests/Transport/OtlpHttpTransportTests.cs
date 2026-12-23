using System.Text.Json;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;
using LogTide.SDK.Transport;
using Xunit;

namespace LogTide.SDK.Tests.Transport;

public class OtlpHttpTransportTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? Path;
        public string? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    private static async Task<JsonElement> Send(ClientOptions options, params Span[] spans)
    {
        var handler = new CaptureHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:1") };
        var transport = new OtlpHttpTransport(http, options);
        await transport.SendSpansAsync(spans);
        Assert.Equal("/v1/otlp/traces", handler.Path);
        return JsonDocument.Parse(handler.Body!).RootElement;
    }

    private static Span NewSpan(string name = "GET /users/{id}")
    {
        var s = new Span("00f067aa0ba902b7", "4bf92f3577b34da6a3ce929d0e0e4736", null, name);
        return s;
    }

    private static JsonElement SpanOf(JsonElement root)
        => root.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans")[0];

    private static JsonElement Attr(JsonElement attrs, string key)
        => attrs.EnumerateArray().First(a => a.GetProperty("key").GetString() == key).GetProperty("value");

    [Fact]
    public async Task UsesCamelCaseOtlpJsonWithScopeAndResource()
    {
        var span = NewSpan();
        span.Finish();
        var root = await Send(new ClientOptions
        {
            ServiceName = "checkout", Environment = "production", Release = "1.2.3"
        }, span);

        var rs = root.GetProperty("resourceSpans")[0];
        var res = rs.GetProperty("resource").GetProperty("attributes");
        Assert.Equal("checkout", Attr(res, "service.name").GetProperty("stringValue").GetString());
        Assert.Equal("production", Attr(res, "deployment.environment").GetProperty("stringValue").GetString());
        Assert.Equal("1.2.3", Attr(res, "service.version").GetProperty("stringValue").GetString());

        var scope = rs.GetProperty("scopeSpans")[0].GetProperty("scope");
        Assert.Equal("LogTide.SDK", scope.GetProperty("name").GetString());
        Assert.Equal(LogTide.SDK.Internal.SdkInfo.Version, scope.GetProperty("version").GetString());
    }

    [Fact]
    public async Task OmitsEnvironmentAndVersionWhenNotConfigured()
    {
        var span = NewSpan();
        span.Finish();
        var root = await Send(new ClientOptions { ServiceName = "svc", Hostname = "" }, span);
        var res = root.GetProperty("resourceSpans")[0].GetProperty("resource").GetProperty("attributes");
        Assert.Single(res.EnumerateArray());
    }

    [Fact]
    public async Task TimestampsAreNineteenDigitStringsAndKindIsSent()
    {
        var span = NewSpan();
        span.Kind = SpanKind.Server;
        span.Finish();
        var s = SpanOf(await Send(new ClientOptions { ServiceName = "svc" }, span));

        Assert.Equal(JsonValueKind.String, s.GetProperty("startTimeUnixNano").ValueKind);
        Assert.Matches(@"^\d{19}$", s.GetProperty("startTimeUnixNano").GetString()!);
        Assert.Matches(@"^\d{19}$", s.GetProperty("endTimeUnixNano").GetString()!);
        Assert.Equal(2, s.GetProperty("kind").GetInt32());
        Assert.False(s.TryGetProperty("parentSpanId", out _));
    }

    [Fact]
    public void NanosecondTimestampsComeFromTheTickClock()
    {
        var span = NewSpan();
        span.Finish();
        var expected = (span.StartTime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) * 100L;
        Assert.Equal(expected, span.StartUnixNano);
        Assert.True(span.EndUnixNano >= span.StartUnixNano);
        Assert.Equal(0, span.StartUnixNano % 100);
    }

    [Fact]
    public async Task AttributesKeepTheirTypes()
    {
        var span = NewSpan();
        span.SetAttribute("http.status_code", 200);
        span.SetAttribute("big", 5_000_000_000L);
        span.SetAttribute("ratio", 0.5);
        span.SetAttribute("ok", true);
        span.SetAttribute("name", "x");
        span.SetAttribute("tags", new[] { "a", "b" });
        span.SetAttribute("nothing", null);
        span.Finish();
        var attrs = SpanOf(await Send(new ClientOptions { ServiceName = "svc" }, span)).GetProperty("attributes");

        Assert.Equal("200", Attr(attrs, "http.status_code").GetProperty("intValue").GetString());
        Assert.Equal("5000000000", Attr(attrs, "big").GetProperty("intValue").GetString());
        Assert.Equal(0.5, Attr(attrs, "ratio").GetProperty("doubleValue").GetDouble());
        Assert.True(Attr(attrs, "ok").GetProperty("boolValue").GetBoolean());
        Assert.Equal("x", Attr(attrs, "name").GetProperty("stringValue").GetString());
        var arr = Attr(attrs, "tags").GetProperty("arrayValue").GetProperty("values");
        Assert.Equal("b", arr[1].GetProperty("stringValue").GetString());
        Assert.DoesNotContain(attrs.EnumerateArray(), a => a.GetProperty("key").GetString() == "nothing");
    }

    [Fact]
    public async Task EventsCarryAttributesAndStatusCarriesMessage()
    {
        var span = NewSpan();
        span.AddEvent("cache.miss", new Dictionary<string, object?> { ["key"] = "k", ["n"] = 3 });
        span.SetStatus(SpanStatus.Error, "boom");
        span.Finish(SpanStatus.Error);
        var s = SpanOf(await Send(new ClientOptions { ServiceName = "svc" }, span));

        var ev = s.GetProperty("events")[0];
        Assert.Equal("cache.miss", ev.GetProperty("name").GetString());
        Assert.Matches(@"^\d{19}$", ev.GetProperty("timeUnixNano").GetString()!);
        Assert.Equal("3", Attr(ev.GetProperty("attributes"), "n").GetProperty("intValue").GetString());
        Assert.Equal(2, s.GetProperty("status").GetProperty("code").GetInt32());
        Assert.Equal("boom", s.GetProperty("status").GetProperty("message").GetString());
    }

    [Fact]
    public async Task LinksParentAndTraceStateAreSent()
    {
        var span = new Span("00f067aa0ba902b7", "4bf92f3577b34da6a3ce929d0e0e4736", "1111111111111111", "job");
        span.TraceState = "ot=th:8";
        span.AddLink("22222222222222222222222222222222", "3333333333333333",
            new Dictionary<string, object?> { ["why"] = "retry" });
        span.Finish();
        var s = SpanOf(await Send(new ClientOptions { ServiceName = "svc" }, span));

        Assert.Equal("1111111111111111", s.GetProperty("parentSpanId").GetString());
        Assert.Equal("ot=th:8", s.GetProperty("traceState").GetString());
        var link = s.GetProperty("links")[0];
        Assert.Equal("22222222222222222222222222222222", link.GetProperty("traceId").GetString());
        Assert.Equal("3333333333333333", link.GetProperty("spanId").GetString());
        Assert.Equal("retry", Attr(link.GetProperty("attributes"), "why").GetProperty("stringValue").GetString());
    }
}
