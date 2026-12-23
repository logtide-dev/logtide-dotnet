using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LogTide.SDK.Core;
using LogTide.SDK.Exceptions;
using LogTide.SDK.Models;
using LogTide.SDK.Tests.Helpers;
using LogTide.SDK.Transport;
using Xunit;

namespace LogTide.SDK.Tests.Transport;

/// <summary>Delivery through outages and refusals, against a server that can be taken away and brought back.</summary>
public sealed class OutageTests : IAsyncLifetime
{
    private IngestServer _server = null!;
    private readonly List<LogTideClient> _clients = new();

    public async Task InitializeAsync() => _server = await IngestServer.Start();

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) await client.DisposeAsync();
        await _server.DisposeAsync();
    }

    private LogTideClient Client(Action<ClientOptions>? configure = null, string path = "")
    {
        var options = new ClientOptions
        {
            FlushIntervalMs = 50, RetryDelayMs = 20, CircuitBreakerResetMs = 100, FlushTimeoutMs = 5000,
        };
        configure?.Invoke(options);
        var client = LogTideClient.FromDsn(_server.Url.Replace("http://", "http://lp_test@") + path, options);
        _clients.Add(client);
        return client;
    }

    private static void Log(LogTideClient client, int from, int count, string? padding = null)
    {
        for (var i = from; i < from + count; i++) client.Info("s", $"m{i:D6}{padding}");
    }

    private static string[] Numbered(int from, int count) =>
        Enumerable.Range(from, count).Select(i => $"m{i:D6}").ToArray();

    private static async Task Until(Func<bool> condition, int ms = 10_000)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.ElapsedMilliseconds < ms, "the condition never held");
            await Task.Delay(10);
        }
    }

    [Fact] // T01
    public async Task ABacklogGoesOutInOrderInBoundedRequests()
    {
        _server.Mode = Mode.Down;
        var client = Client(o => o.BatchSize = 5000);
        Log(client, 0, 3500);
        await Task.Delay(300);
        _server.Mode = Mode.Ok;
        await Until(() => _server.Accepted.Count == 3500);
        Assert.Equal(Numbered(0, 3500), _server.Accepted);
        Assert.All(_server.Requests, r => Assert.InRange(r.Count, 1, 1000));
        Assert.Equal(1, _server.MostAtOnce);
        Assert.Equal(0, client.GetMetrics().LogsDropped);
    }

    [Fact] // T01 with the listener really gone
    public async Task AServerThatRefusesConnectionsAndComesBack()
    {
        var client = Client();
        await _server.Stop();
        Log(client, 0, 250);
        await Task.Delay(300);
        await _server.Restart();
        await Until(() => _server.Accepted.Count == 250);
        Assert.Equal(Numbered(0, 250), _server.Accepted);
    }

    [Fact] // T02
    public async Task NoBodyIsLargerThanTheLimit()
    {
        var client = Client(o => o.MaxBatchBytes = 20_000);
        Log(client, 0, 100, new string('x', 1000));
        await client.FlushAsync();
        Assert.Equal(100, _server.Accepted.Count);
        Assert.All(_server.Requests, r => Assert.True(r.Bytes <= 20_000, $"{r.Bytes}"));
    }

    [Fact] // T03
    public async Task AnOpenBreakerKeepsTheBacklog()
    {
        _server.Mode = Mode.Unavailable;
        var client = Client(o => o.CircuitBreakerThreshold = 2);
        Log(client, 0, 500);
        await Until(() => client.GetMetrics().CircuitBreakerTrips > 0);
        Log(client, 500, 500);
        _server.Mode = Mode.Ok;
        await Until(() => _server.Accepted.Count == 1000);
        Assert.Equal(Numbered(0, 1000), _server.Accepted);
        Assert.Equal(0, client.GetMetrics().LogsDropped);
    }

    [Theory] // T04
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFullBufferDropsTheOldest(bool bytes)
    {
        _server.Mode = Mode.Down;
        var client = Client(o =>
        {
            if (bytes) o.MaxBufferBytes = 30_000;
            else o.MaxBufferSize = 100;
        });
        Log(client, 0, 1000, bytes ? new string('x', 1000) : null);
        await Task.Delay(200);
        _server.Mode = Mode.Ok;
        await client.FlushAsync();
        await Until(() => _server.Accepted.Count + client.GetMetrics().LogsDropped == 1000);
        var kept = _server.Accepted.Count;
        if (bytes) Assert.InRange(kept, 10, 30);
        else Assert.Equal(100, kept);
        Assert.Equal(Numbered(1000 - kept, kept), _server.Accepted.Select(m => m[..7]));
        Assert.Equal(1000 - kept, client.GetMetrics().LogsDropped);
    }

    [Theory] // T05
    [InlineData(400)]
    [InlineData(413)]
    public async Task OneRefusedEntryCostsOnlyItself(int status)
    {
        _server.Refuse = body => body.Contains("poison") ? status : 0;
        var client = Client(o => o.BatchSize = 1000);
        Log(client, 0, 500);
        client.Info("s", "poison");
        Log(client, 500, 499);
        await client.FlushAsync();
        Assert.Equal(Numbered(0, 999), _server.Accepted);
        Assert.True(_server.Requests.Count < 30, $"{_server.Requests.Count} requests");
        Assert.Equal(1, client.GetMetrics().LogsDropped);
    }

    // no periodic send, so that batches are the default 100
    private static void DefaultBatches(ClientOptions o) => o.FlushIntervalMs = 600_000;

    [Fact] // T06: measured at the default batch size
    public async Task AServerThatRefusesEverythingGetsBoundedRequests()
    {
        _server.Refuse = _ => 400;
        var client = Client(DefaultBatches);
        Log(client, 0, 1000);
        await client.FlushAsync();
        await Until(() => client.GetMetrics().LogsDropped == 1000);
        // two batches split to the limit, then one request each
        Assert.True(_server.Requests.Count < 300, $"{_server.Requests.Count} requests");
        Assert.Equal(8, _server.Requests.Count(r => r.Count == 100) - 2);
    }

    [Fact] // T06: splitting comes back once a batch is accepted
    public async Task SplittingResumesAfterABatchIsAccepted()
    {
        _server.Refuse = _ => 413;
        var client = Client(DefaultBatches);
        Log(client, 0, 300);
        await client.FlushAsync();
        _server.Refuse = body => body.Contains("poison") ? 400 : 0;
        Log(client, 300, 100);
        await client.FlushAsync();
        Log(client, 400, 50);
        client.Info("s", "poison");
        Log(client, 450, 49);
        await client.FlushAsync();
        Assert.Equal(Numbered(300, 199), _server.Accepted);
        Assert.Equal(301, client.GetMetrics().LogsDropped);
    }

    [Fact] // T06: small refused batches are not a sign that everything is refused
    public async Task RefusedSingleEntriesDoNotStopSplitting()
    {
        _server.Refuse = body => body.Contains("poison") ? 400 : 0;
        var client = Client(DefaultBatches);
        for (var i = 0; i < 3; i++)
        {
            client.Info("s", "poison");
            await client.FlushAsync();
        }
        Log(client, 0, 20);
        client.Info("s", "poison");
        Log(client, 20, 20);
        await client.FlushAsync();
        Assert.Equal(Numbered(0, 40), _server.Accepted);
        Assert.Equal(4, client.GetMetrics().LogsDropped);
    }

    [Theory] // T07
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    public async Task ARefusalThatWillNotChangeDropsTheBatch(int status)
    {
        _server.Refuse = _ => status;
        var client = Client(o => o.BatchSize = 1000);
        Log(client, 0, 10);
        await client.FlushAsync();
        await Task.Delay(200);
        Assert.Single(_server.Requests);
        Assert.Equal(10, client.GetMetrics().LogsDropped);
    }

    [Fact] // T09
    public async Task AnUnavailableServerGetsTheSameBatchAgain()
    {
        _server.Mode = Mode.Unavailable;
        var client = Client();
        Log(client, 0, 10);
        await Until(() => _server.Requests.Count >= 2);
        _server.Mode = Mode.Ok;
        await Until(() => _server.Accepted.Count == 10);
        var requests = _server.Requests.ToList();
        Assert.Equal(requests[0].Messages, requests[1].Messages);
        Assert.True(client.GetMetrics().Retries >= 1);
    }

    [Fact] // T10
    public async Task ASilentServerIsGivenUpOnAndTheBatchSentLater()
    {
        _server.Mode = Mode.Silent;
        var client = Client(o => { o.HttpTimeoutSeconds = 1; o.MaxBufferSize = 50; });
        Log(client, 0, 10);
        await Until(() => _server.Requests.Count == 1);
        Log(client, 10, 200);
        await Until(() => client.GetMetrics().Errors >= 1);
        _server.Mode = Mode.Ok;
        await Until(() => _server.Accepted.Count >= 50);
        await client.FlushAsync();
        Assert.Equal(210, _server.Accepted.Count + client.GetMetrics().LogsDropped);
        Assert.Equal("m000209", _server.Accepted.Last());
    }

    private sealed class Cycle
    {
        public Cycle Self => this;
    }

    private sealed class Unreadable
    {
        public string Value => throw new InvalidOperationException("no");
    }

    [Fact] // T11
    public async Task AnEntryThatCannotBeSerialisedCostsNoOther()
    {
        var circular = new Dictionary<string, object?> { ["keep"] = "kept" };
        circular["self"] = circular;
        var list = new List<object?>();
        list.Add(list);
        var client = Client(o => o.BatchSize = 1000);
        client.Info("s", "first");
        client.Info("s", "odd", new()
        {
            ["cycle"] = circular, ["list"] = list, ["object"] = new Cycle(), ["throws"] = new Unreadable(),
            ["nan"] = double.NaN, ["delegate"] = () => 1, ["error"] = new InvalidOperationException("boom"), ["fine"] = 3,
        });
        client.Info("s", "last");
        await client.FlushAsync();

        Assert.Equal(["first", "odd", "last"], _server.Accepted);
        var odd = _server.Requests.Single().Body;
        Assert.Contains("\"fine\":3", odd);
        Assert.Contains("\"keep\":\"kept\"", odd);
        Assert.Contains("[circular]", odd);
        Assert.Contains("[unreadable]", odd);
        Assert.Contains("boom", odd);
        Assert.Equal(0, client.GetMetrics().LogsDropped);
    }

    [Theory] // T12
    [InlineData(Mode.Down)]
    [InlineData(Mode.Silent)]
    public async Task FlushAndCloseReturnInTimeWhileTheServerIsAway(Mode mode)
    {
        _server.Mode = mode;
        var client = Client(o => o.FlushTimeoutMs = 1000);
        Log(client, 0, 10);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await client.FlushAsync();
        Assert.True(clock.ElapsedMilliseconds < 2500, $"flush {clock.ElapsedMilliseconds}ms");
        clock.Restart();
        await client.DisposeAsync();
        Assert.True(clock.ElapsedMilliseconds < 2500, $"close {clock.ElapsedMilliseconds}ms");
        Assert.Equal(10, client.GetMetrics().LogsDropped);
    }

    [Fact] // T13
    public async Task CloseTriesEvenWithTheBreakerOpen()
    {
        _server.Mode = Mode.Unavailable;
        var client = Client(o => { o.CircuitBreakerThreshold = 1; o.CircuitBreakerResetMs = 60_000; });
        Log(client, 0, 300);
        await Until(() => client.GetMetrics().CircuitBreakerTrips == 1);
        _server.Mode = Mode.Ok;
        await client.DisposeAsync();
        Assert.Equal(Numbered(0, 300), _server.Accepted);
        Assert.Equal(0, client.GetMetrics().LogsDropped);
    }

    [Fact] // T15
    public async Task SpansFollowTheSameRules()
    {
        _server.Mode = Mode.Down;
        var client = Client(o => o.BatchSize = 5000);
        for (var i = 0; i < 2500; i++) client.FinishSpan(client.StartSpan($"m{i:D6}"));
        await Task.Delay(200);
        _server.Mode = Mode.Ok;
        await Until(() => _server.Spans.Count == 2500);
        Assert.Equal(Numbered(0, 2500), _server.Spans);
        Assert.All(_server.Requests, r => Assert.InRange(r.Count, 1, 1000));
        // the server has them before the client has read its answer
        await Until(() => client.GetMetrics().SpansSent == 2500);

        _server.Refuse = body => body.Contains("poison") ? 400 : 0;
        client.FinishSpan(client.StartSpan("good"));
        client.FinishSpan(client.StartSpan("poison"));
        await client.FlushAsync();
        Assert.Contains("good", _server.Spans);
        Assert.Equal(1, client.GetMetrics().SpansDropped);

        _server.Refuse = _ => 401;
        var before = _server.Requests.Count;
        client.FinishSpan(client.StartSpan("refused"));
        await client.FlushAsync();
        await Task.Delay(200);
        Assert.Equal(before + 1, _server.Requests.Count);
        Assert.Equal(2, client.GetMetrics().SpansDropped);
    }

    [Fact] // T15: a span attribute that cannot be written
    public async Task AnOddSpanAttributeCostsNoSpan()
    {
        var client = Client();
        var list = new List<object>();
        list.Add(list);
        var span = client.StartSpan("odd");
        span.SetAttribute("cycle", list);
        span.SetAttribute("fine", "kept");
        client.FinishSpan(span);
        await client.FlushAsync();
        Assert.Equal(["odd"], _server.Spans);
        Assert.Contains("kept", _server.Requests.Single().Body);
    }

    [Fact] // T16
    public async Task NothingIsSentAfterCloseAndWhatIsCapturedIsCounted()
    {
        var client = Client();
        await client.DisposeAsync();
        client.Info("s", "late");
        client.FinishSpan(client.StartSpan("late"));
        await client.FlushAsync();
        await client.DisposeAsync();
        Assert.Empty(_server.Requests);
        Assert.Equal(1, client.GetMetrics().LogsDropped);
        Assert.Equal(1, client.GetMetrics().SpansDropped);
    }

    [Fact] // flush and capture together
    public async Task CapturingWhileFlushingDoesNotDeadlock()
    {
        var client = Client(o => o.BatchSize = 10);
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < 200; i++)
            {
                Log(client, w * 1000 + i, 1);
                if (i % 20 == 0) await client.FlushAsync();
            }
        }));
        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(30));
        await client.FlushAsync();
        Assert.Equal(800, _server.Accepted.Distinct().Count());
        Assert.Equal(1, _server.MostAtOnce);
    }

    [Fact] // a process that ends without closing
    public async Task TheExitHookSendsWhatIsBuffered()
    {
        var client = Client(o => o.FlushIntervalMs = 600_000);
        Log(client, 0, 250);
        await Task.Run(LogTideClient.FlushAllAtExit);
        Assert.Equal(250, _server.Accepted.Count);
    }

    [Theory] // 002 §1 and §3
    [InlineData("/logtide")]
    [InlineData("/logtide/api/v1/ingest")]
    public async Task ABasePathIsKept(string path)
    {
        var client = Client(path: path);
        client.Info("s", "m");
        client.FinishSpan(client.StartSpan("s"));
        await client.FlushAsync();
        Assert.Equal(["/logtide/api/v1/ingest", "/logtide/v1/otlp/traces"],
            _server.Requests.Select(r => r.Path).Order());
    }

    // T08 and T14 run on a clock the test moves

    private static LogTideClient OnClock(FakeTransport transport, ManualTime time, Action<ClientOptions>? configure = null)
    {
        var options = new ClientOptions { ApiUrl = "http://localhost", ApiKey = "k" };
        configure?.Invoke(options);
        return new LogTideClient(options, transport, transport, time: time);
    }

    [Fact] // T08
    public async Task RetryAfterIsHonoured()
    {
        var time = new ManualTime();
        var transport = new FakeTransport { ThrowOn = new ApiException(429, "slow down") { RetryAfterMs = 40_000 } };
        var client = OnClock(transport, time);
        client.Info("s", "m");
        await time.Advance(TimeSpan.FromSeconds(5), client);
        transport.ThrowOn = null;
        await time.Advance(TimeSpan.FromSeconds(39), client);
        Assert.Empty(transport.LogBatches);
        await time.Advance(TimeSpan.FromSeconds(2), client);
        Assert.Single(transport.LogBatches);
        await client.DisposeAsync();
    }

    [Theory] // T14
    [InlineData(20, 100)]
    [InlineData(60, 100)]
    [InlineData(20, 50)]
    [InlineData(60, 50)]
    [InlineData(20, 200)]
    [InlineData(60, 200)]
    public async Task AnOutageWithDefaultSettingsLosesNothing(int seconds, int rate)
    {
        var time = new ManualTime();
        var transport = new FakeTransport { ThrowOn = new HttpRequestException("refused") };
        var client = OnClock(transport, time);
        var sent = 0;
        for (var tick = 0; tick < (seconds + 20) * 10; tick++)
        {
            if (tick == seconds * 10) transport.ThrowOn = null;
            for (var i = 0; i < rate / 10; i++, sent++) client.Info("s", $"m{sent:D6}");
            await time.Advance(TimeSpan.FromMilliseconds(100), client);
        }
        Assert.Equal(Numbered(0, sent), transport.LogBatches.SelectMany(b => b).Select(e => e.Message));
        Assert.All(transport.LogBatches, b => Assert.InRange(b.Count, 1, 1000));
        Assert.Equal(0, client.GetMetrics().LogsDropped);
        await client.DisposeAsync();
    }
}
