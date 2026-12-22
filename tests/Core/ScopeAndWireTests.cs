using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LogTide.SDK.Core;
using LogTide.SDK.Middleware;
using LogTide.SDK.Models;
using LogTide.SDK.Tests.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LogTide.SDK.Tests.Core;

/// <summary>The scope's user and tags, and what reaches the server for values JSON does not carry well.</summary>
public sealed class ScopeAndWireTests : IAsyncLifetime
{
    private IngestServer _server = null!;
    private readonly List<LogTideClient> _clients = new();

    public async Task InitializeAsync() => _server = await IngestServer.Start();

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) await client.DisposeAsync();
        await _server.DisposeAsync();
    }

    private LogTideClient Client(Action<ClientOptions>? configure = null)
    {
        var options = new ClientOptions { FlushIntervalMs = 600_000 };
        configure?.Invoke(options);
        var client = LogTideClient.FromDsn(_server.Url.Replace("http://", "http://lp_test@"), options);
        _clients.Add(client);
        return client;
    }

    /// <summary>Every log entry the server received, by message.</summary>
    private async Task<Dictionary<string, JsonElement>> Logs(LogTideClient client)
    {
        await client.FlushAsync();
        return _server.Requests.Where(r => r.Path.EndsWith("ingest"))
            .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("logs").EnumerateArray().ToList())
            .ToDictionary(e => e.GetProperty("message").GetString()!);
    }

    private async Task<JsonElement> Metadata(Action<LogTideClient> log)
    {
        var client = Client();
        log(client);
        return (await Logs(client))["m"].GetProperty("metadata");
    }

    private static string Raw(JsonElement metadata, string key) => metadata.GetProperty(key).GetRawText();

    // user and tags

    [Fact]
    public async Task LogsCarryTheScopesUserAndTags()
    {
        var metadata = await Metadata(client =>
        {
            using var scope = LogTideScope.Create();
            scope.SetUser(42, "a@example.com", "alice", new Dictionary<string, object?> { ["plan"] = "pro" });
            scope.SetTag("tier", "gold");
            scope.SetTag("region", "eu");
            scope.SetTag("gone", "x");
            scope.RemoveTag("gone");
            client.Info("s", "m", new() { ["tags"] = new Dictionary<string, string> { ["region"] = "entry", ["own"] = "1" } });
        });
        Assert.Equal("""{"id":42,"email":"a@example.com","username":"alice","plan":"pro"}""", Raw(metadata, "user"));
        var tags = metadata.GetProperty("tags");
        // scope tags win over entry tags
        Assert.Equal("eu", tags.GetProperty("region").GetString());
        Assert.Equal("gold", tags.GetProperty("tier").GetString());
        Assert.Equal("1", tags.GetProperty("own").GetString());
        Assert.False(tags.TryGetProperty("gone", out _));
    }

    [Fact]
    public async Task TheEntrysOwnUserWinsAndAClearedUserIsGone()
    {
        var client = Client();
        using (var scope = LogTideScope.Create())
        {
            scope.SetUser("u-1");
            client.Info("s", "own", new() { ["user"] = new Dictionary<string, object?> { ["id"] = "mine" } });
            scope.SetUser(null);
            client.Info("s", "cleared");
        }
        client.Info("s", "outside");
        var logs = await Logs(client);
        Assert.Equal("""{"id":"mine"}""", Raw(logs["own"].GetProperty("metadata"), "user"));
        Assert.False(logs["cleared"].GetProperty("metadata").TryGetProperty("user", out _));
        Assert.False(logs["outside"].GetProperty("metadata").TryGetProperty("tags", out _));
    }

    [Fact] // copied at capture, and into the entry only: a dictionary the caller keeps carries nothing over
    public async Task UserAndTagsDoNotLeakThroughAReusedDictionary()
    {
        var client = Client();
        var reused = new Dictionary<string, object?> { ["k"] = "v" };
        using (var scope = LogTideScope.Create())
        {
            scope.SetUser("first");
            scope.SetTag("t", "1");
            client.Info("s", "one", reused);
            scope.SetUser("changed-after");
        }
        client.Info("s", "two", reused);
        var logs = await Logs(client);
        Assert.Contains("first", Raw(logs["one"].GetProperty("metadata"), "user"));
        Assert.False(logs["two"].GetProperty("metadata").TryGetProperty("user", out _));
        Assert.False(logs["two"].GetProperty("metadata").TryGetProperty("tags", out _));
        Assert.Equal(["k"], reused.Keys);
    }

    [Fact]
    public async Task ScopesOfConcurrentFlowsDoNotShareAndANestedOneInherits()
    {
        var client = Client();
        using var outer = LogTideScope.Create();
        outer.SetTag("app", "shop");
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            using var scope = LogTideScope.Create();
            scope.SetUser($"u{i}");
            scope.SetTag("flow", $"f{i}");
            await Task.Delay(Random.Shared.Next(10));
            client.Info("s", $"m{i}");
        })));
        client.Info("s", "outer");
        var logs = await Logs(client);
        Assert.All(Enumerable.Range(0, 20), i =>
        {
            var metadata = logs[$"m{i}"].GetProperty("metadata");
            Assert.Equal($$"""{"id":"u{{i}}"}""", Raw(metadata, "user"));
            Assert.Equal($"f{i}", metadata.GetProperty("tags").GetProperty("flow").GetString());
            Assert.Equal("shop", metadata.GetProperty("tags").GetProperty("app").GetString());
        });
        Assert.False(logs["outer"].GetProperty("metadata").TryGetProperty("user", out _));
        Assert.Equal("""{"app":"shop"}""", Raw(logs["outer"].GetProperty("metadata"), "tags"));
    }

    [Fact] // 005: the request span gets the user and tags, without overriding what is there
    public async Task TheServerSpanCarriesTheRequestsUserAndTagsOnly()
    {
        var client = Client();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<ILogTideClient>(client);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseLogTide("s");
        app.MapGet("/u/{id}", (string id) =>
        {
            var scope = LogTideScope.Current!;
            if (id != "anonymous") scope.SetUser(id, "a@example.com", "alice");
            scope.SetTag("tenant", id);
            scope.SetTag("http.method", "not this");
            client.Info("s", id);
            return "ok";
        });
        await app.StartAsync();
        using (var http = new HttpClient())
        {
            var url = app.Urls.First();
            await Task.WhenAll(http.GetStringAsync($"{url}/u/ann"), http.GetStringAsync($"{url}/u/anonymous"));
        }
        await app.StopAsync();
        await client.FlushAsync();

        var spans = _server.Requests.Where(r => r.Path.EndsWith("traces"))
            .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("resourceSpans")[0]
                .GetProperty("scopeSpans")[0].GetProperty("spans").EnumerateArray().ToList())
            .Select(s => s.GetProperty("attributes").EnumerateArray().ToDictionary(
                a => a.GetProperty("key").GetString()!,
                a => a.GetProperty("value").EnumerateObject().First().Value.ToString()))
            .ToList();
        var ann = spans.Single(a => a.GetValueOrDefault("enduser.id") == "ann");
        Assert.Equal("a@example.com", ann["user.email"]);
        Assert.Equal("alice", ann["user.name"]);
        Assert.Equal("ann", ann["tenant"]);
        Assert.Equal("GET", ann["http.method"]);
        var anonymous = spans.Single(a => a.GetValueOrDefault("tenant") == "anonymous");
        Assert.False(anonymous.ContainsKey("enduser.id"));
    }

    // values

    private sealed record Holder(long Big, (string, int) Pair);

    [Fact]
    public async Task IntegersAServerWouldRoundAreStrings()
    {
        const long limit = 9007199254740992;
        var metadata = await Metadata(client => client.Info("s", "m", new()
        {
            ["at"] = limit, ["over"] = limit + 1, ["under"] = -limit - 1, ["small"] = 42L,
            ["u64"] = ulong.MaxValue, ["huge"] = BigInteger.Pow(2, 80), ["little"] = new BigInteger(5),
            ["nested"] = new Holder(long.MaxValue, ("a", 1)), ["keys"] = new Dictionary<long, long> { [long.MaxValue] = 1 },
            ["circular"] = Circular(new BigInteger(7)),
        }));
        Assert.Equal("9007199254740992", Raw(metadata, "at"));
        Assert.Equal("\"9007199254740993\"", Raw(metadata, "over"));
        Assert.Equal("\"-9007199254740993\"", Raw(metadata, "under"));
        Assert.Equal("42", Raw(metadata, "small"));
        Assert.Equal("\"18446744073709551615\"", Raw(metadata, "u64"));
        Assert.Equal("\"1208925819614629174706176\"", Raw(metadata, "huge"));
        Assert.Equal("\"5\"", Raw(metadata, "little"));
        Assert.Contains("\"9223372036854775807\"", Raw(metadata, "nested"));
        Assert.Equal("""{"9223372036854775807":1}""", Raw(metadata, "keys"));
        Assert.Contains("\"7\"", Raw(metadata, "circular"));
    }

    private static Dictionary<string, object?> Circular(object value)
    {
        var map = new Dictionary<string, object?> { ["v"] = value };
        map["self"] = map;
        return map;
    }

    [Fact]
    public async Task TuplesAreTheirItems()
    {
        var metadata = await Metadata(client => client.Info("s", "m", new()
        {
            ["value"] = (1, "two", (3, 4)), ["reference"] = Tuple.Create(1, 2), ["circular"] = Circular((5, 6)),
        }));
        Assert.Equal("""[1,"two",[3,4]]""", Raw(metadata, "value"));
        Assert.Equal("[1,2]", Raw(metadata, "reference"));
        Assert.Contains("[5,6]", Raw(metadata, "circular"));
    }

    [Fact]
    public async Task ALargeFieldIsTrimmedAndTheRestKept()
    {
        var metadata = await Metadata(client => client.Info("s", "m", new()
        {
            ["text"] = new string('x', 200_000), ["unicode"] = new string('é', 20_000),
            ["list"] = Enumerable.Range(0, 5000).ToList(),
            ["object"] = new Dictionary<string, object?> { ["id"] = 7, ["body"] = new string('y', 50_000) },
            ["after"] = "still here",
        }));
        Assert.True(metadata.GetProperty("_truncated").GetBoolean());
        Assert.Equal("still here", metadata.GetProperty("after").GetString());
        foreach (var key in new[] { "text", "unicode", "list", "object" })
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(Raw(metadata, key)), 1, 10_240);
        Assert.StartsWith("xxxx", metadata.GetProperty("text").GetString());
        Assert.Contains("truncated", metadata.GetProperty("text").GetString());
        Assert.Equal(7, metadata.GetProperty("object").GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task ManyFieldsStayUnderTheEntryLimitAndTheExceptionKeepsItsShape()
    {
        var metadata = await Metadata(client =>
        {
            var fields = Enumerable.Range(0, 40).ToDictionary(i => $"f{i}", i => (object?)new string('z', 9000));
            fields["exception"] = LogTideClient.SerializeException(Deep(150));
            client.Info("s", "m", fields);
        });
        var request = _server.Requests.Single();
        Assert.True(request.Bytes < 130_000, $"{request.Bytes}");
        var exception = metadata.GetProperty("exception");
        Assert.Equal(typeof(InvalidOperationException).FullName, exception.GetProperty("type").GetString());
        Assert.Equal("csharp", exception.GetProperty("language").GetString());
        Assert.True(exception.GetProperty("stacktrace").GetArrayLength() > 0);
        Assert.InRange(Raw(metadata, "exception").Length, 1, 10_240);
    }

    [Fact] // 003 §4: innermost first, so that the throwing line leads, and the innermost are the ones kept
    public void FramesAreInnermostFirst()
    {
        var frames = (List<Dictionary<string, object?>>)LogTideClient.SerializeException(Outer())["stacktrace"]!;
        AssertThrownHere(frames[0]["function"], frames[0]["line"]);
        Assert.EndsWith(nameof(Outer), (string)frames[^1]["function"]!);

        var deep = (List<Dictionary<string, object?>>)LogTideClient.SerializeException(Deep(150))["stacktrace"]!;
        Assert.Equal(100, deep.Count);
        AssertThrownHere(deep[0]["function"], deep[0]["line"]);
        Assert.EndsWith(nameof(Recurse), (string)deep[^1]["function"]!);
    }

    [Fact] // trimming for size takes the outermost frames, never the throwing one
    public async Task TrimmingAStackKeepsTheThrowingLine()
    {
        var metadata = await Metadata(client =>
            client.Info("s", "m", new() { ["exception"] = LogTideClient.SerializeException(Deep(150)) }));
        var frames = metadata.GetProperty("exception").GetProperty("stacktrace");
        Assert.InRange(frames.GetArrayLength(), 5, 99);
        AssertThrownHere(frames[0].GetProperty("function").GetString(), frames[0].GetProperty("line").GetInt32());
    }

    private static int _throwingLine;

    private static void AssertThrownHere(object? function, object? line)
    {
        Assert.EndsWith(nameof(Throw), (string)function!);
        Assert.Equal(_throwingLine, line);
    }

    private static Exception Outer()
    {
        try { Throw(); }
        catch (Exception e) { return e; }
        return null!;
    }

    private static int Line([CallerLineNumber] int line = 0) => line;

    private static void Throw()
    {
        _throwingLine = Line() + 1;
        throw new InvalidOperationException("boom");
    }

    private static Exception Deep(int depth)
    {
        try { Recurse(depth); }
        catch (Exception e) { return e; }
        return null!;
    }

    private static int Recurse(int depth)
    {
        if (depth == 0) Throw();
        return depth == 0 ? 0 : Recurse(depth - 1) + 1;
    }

    // the host name

    [Fact]
    public async Task LogsAndSpansNameTheHost()
    {
        var client = Client();
        client.Info("s", "m");
        client.FinishSpan(client.StartSpan("x"));
        var entry = (await Logs(client))["m"];
        Assert.Equal(Environment.MachineName, entry.GetProperty("hostname").GetString());
        Assert.Equal(Environment.MachineName, entry.GetProperty("metadata").GetProperty("hostname").GetString());
        var spans = _server.Requests.Single(r => r.Path.EndsWith("traces")).Body;
        Assert.Contains("\"key\":\"host.name\",\"value\":{\"stringValue\":\"" + Environment.MachineName + "\"}", spans);
    }

    [Theory]
    [InlineData("web-01")]
    [InlineData("")]
    public async Task TheHostNameCanBeSetOrLeftOut(string hostname)
    {
        var client = Client(o => o.Hostname = hostname);
        client.Info("s", "m");
        client.FinishSpan(client.StartSpan("x"));
        var entry = (await Logs(client))["m"];
        Assert.Equal(hostname != "", entry.TryGetProperty("hostname", out var sent));
        if (hostname != "") Assert.Equal(hostname, sent.GetString());
        Assert.Equal(hostname != "", _server.Requests.Single(r => r.Path.EndsWith("traces")).Body.Contains("host.name"));
    }

    // a refused key

    [Fact]
    public async Task ARefusedKeyIsWarnedOnceForLogsAndSpansTogether()
    {
        _server.Refuse = _ => 401;
        var client = Client(o => o.Debug = true);
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(TextWriter.Synchronized(output));
        try
        {
            for (var i = 0; i < 2; i++)
            {
                client.Info("s", "m");
                client.FinishSpan(client.StartSpan("x"));
                await client.FlushAsync();
            }
        }
        finally
        {
            Console.SetOut(console);
        }
        Assert.Single(output.ToString().Split('\n'), line => line.Contains("API key"));
    }
}
