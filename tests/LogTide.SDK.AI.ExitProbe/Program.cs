using System.ClientModel;
using LogTide.SDK.Core;
using LogTide.SDK.Models;
using LogTide.SDK.OpenAI;
using OpenAI;

var server = args[0];
var logtide = LogTideClient.FromDsn(server.Replace("http://", "http://lp_test@"),
    new ClientOptions { FlushIntervalMs = 600_000, MaxRetries = 0 });
var chat = new LogTideOpenAIClient(logtide, new ApiKeyCredential("k"),
    new OpenAIClientOptions { Endpoint = new Uri(server + "/v1") }).GetChatClient("gpt-exit");

var stream = chat.CompleteChatStreamingAsync("hi").GetAsyncEnumerator();
await stream.MoveNextAsync();
