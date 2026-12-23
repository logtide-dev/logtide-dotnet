using System.Reflection;
using Anthropic;
using LogTide.SDK.AI;
using Beta = Anthropic.Services.Beta;
using BetaModels = Anthropic.Models.Beta.Messages;
using Services = Anthropic.Services;

namespace LogTide.SDK.Anthropic;

/// <summary>
/// Keeps the conversation and parent span of a streaming call for the request it sends when read. Nothing
/// is taken when a service is read: an application may keep it for its whole life. Every member is
/// forwarded to the client. A generated proxy, so that a member added by a later version of the client is
/// forwarded too.
/// </summary>
internal class ContextProxy<T> : DispatchProxy where T : class
{
    private T _inner = null!;

    public static T Wrap(T inner)
    {
        var proxy = Create<T, ContextProxy<T>>();
        ((ContextProxy<T>)(object)proxy)._inner = inner;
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
                return Wrap((T)Forward()!);
            case "CreateStreaming" when args is [_, CancellationToken token]:
                var context = AiContext.Capture();
                return Forward() switch
                {
                    IAsyncEnumerable<global::Anthropic.Models.Messages.RawMessageStreamEvent> events =>
                        context.Restore(events, token),
                    IAsyncEnumerable<BetaModels::BetaRawMessageStreamEvent> events => context.Restore(events, token),
                    var other => other,
                };
            case "Create" when args is [_, CancellationToken token]:
                // sent now, in the current context: only the token is remembered
                return AiContext.Capture().Run(Forward, token);
            default:
                return Forward();
        }
    }
}
