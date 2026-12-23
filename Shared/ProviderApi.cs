using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LogTide.SDK.AI.Hooks;

/// <summary>Collects the events of a stream into the shape <see cref="ProviderApi.Response"/> reads.</summary>
internal interface IStreamCollector
{
    void Add(JsonObject data);
    JsonObject Result();
}

/// <summary>How to read the requests and answers of one API.</summary>
internal abstract partial class ProviderApi
{
    public virtual string Operation => "chat";

    /// <summary>Record the content of a request. Only called with content capture on.</summary>
    public virtual void Request(AiCall call, JsonObject body) { }

    public abstract void Response(AiCall call, JsonObject data);

    public virtual IStreamCollector? Stream(bool capture) => null;

    /// <summary>The conversation the provider itself keeps.</summary>
    public virtual string? Conversation(JsonObject body) => null;

    /// <summary>True for the last event of a stream.</summary>
    public virtual bool IsLast(string? type) => false;

    /// <summary>A short code is safe to record; anything longer could be free text.</summary>
    public static string ErrorCode(params string?[] candidates) =>
        candidates.FirstOrDefault(c => c != null && c != "error" && Code().IsMatch(c)) ?? "response_failed";

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex Code();
}
