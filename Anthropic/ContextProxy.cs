using System.Reflection;
using System.Text.Json;
using Anthropic;
using LogTide.SDK.AI;
using Beta = Anthropic.Services.Beta;
using BetaModels = Anthropic.Models.Beta.Messages;
using Services = Anthropic.Services;

namespace LogTide.SDK.Anthropic;

/// <summary>
/// Keeps the conversation and parent span of the application's call for requests sent later: by a
/// stream, a tool runner or a message thread. Every member is forwarded to the client. A generated proxy,
/// so that a member added by a later version of the client is forwarded too.
/// </summary>
internal class ContextProxy<T> : DispatchProxy where T : class
{
    private T _inner = null!;

    // the context of when the application reached for this object, which is what a helper starts from
    private AiContext _made = null!;

    public static T Wrap(T inner, AiContext? made = null)
    {
        var proxy = Create<T, ContextProxy<T>>();
        var self = (ContextProxy<T>)(object)proxy;
        self._inner = inner;
        self._made = AiContext.Capture(made);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        args ??= [];
        object? Forward() => method!.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);

        switch (method!.Name)
        {
            case "get_Messages" when method.ReturnType == typeof(Beta::IMessageService):
                return ContextProxy<Beta::IMessageService>.Wrap((Beta::IMessageService)Forward()!);
            case "WithOptions" when method.ReturnType == typeof(T):
                return Wrap((T)Forward()!, _made);
            case "Create" when args is [var parameters, CancellationToken token]:
                return Capture(parameters).Run(Forward, token);
            case "CreateStreaming" when args is [var parameters, CancellationToken token]:
                var context = Capture(parameters);
                return Forward() switch
                {
                    IAsyncEnumerable<global::Anthropic.Models.Messages.RawMessageStreamEvent> events =>
                        context.Restore(events, token),
                    IAsyncEnumerable<BetaModels::BetaRawMessageStreamEvent> events => context.Restore(events, token),
                    var other => other,
                };
            default:
                return Forward();
        }
    }

    // A tool runner sends on its own: it keeps the context it was made in. Anything else is a call of the
    // application, a thread's Send included, so what is current wins.
    private AiContext Capture(object? parameters) => AiContext.Capture(_made,
        preferMade: parameters is BetaModels::MessageCreateParams p && FromToolRunner(p.RawHeaderData));

    private static bool FromToolRunner(IReadOnlyDictionary<string, JsonElement> headers) => headers.Any(h =>
        h.Key.Equals("x-stainless-helper", StringComparison.OrdinalIgnoreCase)
        && h.Value.ToString().Contains("BetaToolRunner", StringComparison.Ordinal));
}
