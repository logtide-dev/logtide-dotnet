using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LogTide.SDK.Tests.Helpers;

public enum Mode { Ok, Down, Silent, Unavailable }

internal sealed record Request(string Path, string Body, int Bytes, IReadOnlyList<string> Messages)
{
    public int Count => Messages.Count;
}

/// <summary>A stand-in for the LogTide ingestion endpoints, with its limits.</summary>
internal sealed class IngestServer : IAsyncDisposable
{
    private WebApplication _app = null!;
    private int _inFlight;

    public string Url { get; private set; } = "";
    public volatile Mode Mode;
    public Func<string, int>? Refuse { get; set; }
    public ConcurrentQueue<Request> Requests { get; } = new();
    private readonly ConcurrentQueue<string> _accepted = new();
    private readonly ConcurrentQueue<string> _spans = new();
    public IReadOnlyCollection<string> Accepted => _accepted;
    public IReadOnlyCollection<string> Spans => _spans;
    public int MostAtOnce;

    public static async Task<IngestServer> Start()
    {
        var server = new IngestServer();
        await server.Listen("http://127.0.0.1:0");
        return server;
    }

    private async Task Listen(string url)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(url);
        builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 50_000_000);
        _app = builder.Build();
        _app.Run(Serve);
        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task Stop()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await _app.StopAsync(cts.Token);
        await _app.DisposeAsync();
    }

    public Task Restart() => Listen(Url);

    private async Task Serve(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var body = await reader.ReadToEndAsync();
        if (Mode == Mode.Down)
        {
            ctx.Abort();
            return;
        }
        var path = ctx.Request.Path.Value!;
        var spans = path.EndsWith("/v1/otlp/traces");
        var names = Names(body, spans);
        var now = Interlocked.Increment(ref _inFlight);
        MostAtOnce = Math.Max(MostAtOnce, now);
        try
        {
            Requests.Enqueue(new Request(path, body, Encoding.UTF8.GetByteCount(body), names));
            if (Mode == Mode.Silent)
            {
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                return;
            }
            var status = Mode == Mode.Unavailable ? 503
                : names.Count > 1000 ? 400
                : Encoding.UTF8.GetByteCount(body) > 10_000_000 ? 413
                : Refuse?.Invoke(body) ?? 0;
            if (status != 0)
            {
                ctx.Response.StatusCode = status;
                return;
            }
            foreach (var name in names) (spans ? _spans : _accepted).Enqueue(name);
            await ctx.Response.WriteAsync("{}");
        }
        catch (OperationCanceledException)
        {
            // the client gave up
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private static List<string> Names(string body, bool spans)
    {
        using var doc = JsonDocument.Parse(body);
        if (!spans)
            return doc.RootElement.GetProperty("logs").EnumerateArray()
                .Select(e => e.GetProperty("message").GetString()!).ToList();
        return doc.RootElement.GetProperty("resourceSpans")[0].GetProperty("scopeSpans")[0].GetProperty("spans")
            .EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();
    }

    public async ValueTask DisposeAsync() => await Stop();
}
