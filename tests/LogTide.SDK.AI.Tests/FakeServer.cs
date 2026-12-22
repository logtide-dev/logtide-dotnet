using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LogTide.SDK.Core;
using LogTide.SDK.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogTide.SDK.AI.Tests;

/// <summary>What the fake provider answers to one request.</summary>
public sealed record Reply(string Body, int Status = 200, bool Sse = false)
{
    /// <summary>Drop the connection after the body.</summary>
    public bool Cut { get; init; }

    /// <summary>Send the body, then wait for this before ending.</summary>
    public Task? Hold { get; init; }

    public TimeSpan Delay { get; init; }

    public static Reply Json(string body, int status = 200) => new(body, status);

    public static Reply Events(params string[] events) => new(string.Concat(events), Sse: true);
}

public sealed record Received(string Path, string Body);

/// <summary>One local server playing both a model provider and LogTide.</summary>
public sealed class FakeServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<string> _exports = new();

    public ConcurrentQueue<Received> Requests { get; } = new();
    public ConcurrentQueue<Reply> Replies { get; } = new();
    public Func<Received, Reply>? Handler { get; set; }
    public string Url { get; }
    public LogTideClient LogTide { get; }

    private FakeServer(WebApplication app, string url)
    {
        _app = app;
        Url = url;
        LogTide = LogTideClient.FromDsn(url.Replace("http://", "http://lp_test@"),
            new ClientOptions { FlushIntervalMs = 600_000, BatchSize = 10_000, MaxRetries = 0 });
    }

    public static async Task<FakeServer> Start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        FakeServer? server = null;
        app.Run(ctx => server!.Serve(ctx));
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server = new FakeServer(app, url);
        return server;
    }

    private async Task Serve(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var body = await reader.ReadToEndAsync();
        var path = ctx.Request.Path.Value!;
        if (path.StartsWith("/v1/otlp/") || path.StartsWith("/api/"))
        {
            _exports.Enqueue(body);
            await ctx.Response.WriteAsync("{}");
            return;
        }
        var received = new Received(path, body);
        Requests.Enqueue(received);
        if (!Replies.TryDequeue(out var reply))
            reply = Handler?.Invoke(received) ?? Reply.Json("{\"error\":{\"message\":\"no reply queued\"}}", 418);
        if (reply.Delay > TimeSpan.Zero) await Task.Delay(reply.Delay, ctx.RequestAborted);
        ctx.Response.StatusCode = reply.Status;
        ctx.Response.ContentType = reply.Sse ? "text/event-stream" : "application/json";
        if (reply.Status == 429 || reply.Status >= 500) ctx.Response.Headers["retry-after-ms"] = "1";
        await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(reply.Body));
        await ctx.Response.Body.FlushAsync();
        if (reply.Hold != null) await Task.WhenAny(reply.Hold, Task.Delay(Timeout.Infinite, ctx.RequestAborted));
        if (reply.Cut)
        {
            await Task.Delay(50);
            ctx.Abort();
        }
    }

    /// <summary>Everything exported to LogTide so far, as sent.</summary>
    public async Task<string> Export()
    {
        await LogTide.FlushAsync();
        return string.Join("\n", _exports);
    }

    public async Task<List<ExportedSpan>> Spans()
    {
        await LogTide.FlushAsync();
        return await ExportedSpans();
    }

    /// <summary>What has arrived, without asking the client to send anything.</summary>
    public async Task<List<ExportedSpan>> ExportedSpans()
    {
        await Task.Yield();
        var spans = new List<ExportedSpan>();
        foreach (var payload in _exports)
        {
            using var doc = JsonDocument.Parse(payload);
            if (!doc.RootElement.TryGetProperty("resourceSpans", out var resources)) continue;
            foreach (var resource in resources.EnumerateArray())
            foreach (var scope in resource.GetProperty("scopeSpans").EnumerateArray())
            foreach (var span in scope.GetProperty("spans").EnumerateArray())
                spans.Add(ExportedSpan.Parse(span));
        }
        return spans;
    }

    public async Task<ExportedSpan> Span() => Assert.Single(await Spans());

    public async ValueTask DisposeAsync()
    {
        await LogTide.DisposeAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await _app.StopAsync(cts.Token);
        await _app.DisposeAsync();
    }
}

public sealed record ExportedSpan(string Name, int Kind, string TraceId, string SpanId, string? ParentSpanId,
    int Status, Dictionary<string, object> Attributes, List<string> Events)
{
    public DateTimeOffset End { get; init; }

    public static ExportedSpan Parse(JsonElement s) => Fields(s) with
    {
        End = DateTimeOffset.UnixEpoch.AddTicks(long.Parse(s.GetProperty("endTimeUnixNano").GetString()!) / 100),
    };

    private static ExportedSpan Fields(JsonElement s) => new(
        s.GetProperty("name").GetString()!,
        s.GetProperty("kind").GetInt32(),
        s.GetProperty("traceId").GetString()!,
        s.GetProperty("spanId").GetString()!,
        s.TryGetProperty("parentSpanId", out var p) ? p.GetString() : null,
        s.GetProperty("status").GetProperty("code").GetInt32(),
        s.GetProperty("attributes").EnumerateArray().ToDictionary(
            a => a.GetProperty("key").GetString()!, a => Value(a.GetProperty("value"))),
        s.GetProperty("events").EnumerateArray().Select(e => e.GetRawText()).ToList());

    private static object Value(JsonElement v)
    {
        var p = v.EnumerateObject().First();
        return p.Name switch
        {
            "intValue" => long.Parse(p.Value.GetString()!),
            "arrayValue" => string.Join(",", p.Value.GetProperty("values").EnumerateArray().Select(Value)),
            "boolValue" => p.Value.GetBoolean(),
            "doubleValue" => p.Value.GetDouble(),
            _ => p.Value.GetString()!,
        };
    }

    public object? this[string key] => Attributes.GetValueOrDefault(key);

    public long? Input => this["gen_ai.usage.input_tokens"] as long?;
    public long? Output => this["gen_ai.usage.output_tokens"] as long?;
    public long? CacheRead => this["gen_ai.usage.cache_read.input_tokens"] as long?;
    public long? CacheWrite => this["gen_ai.usage.cache_write.input_tokens"] as long?;
}
