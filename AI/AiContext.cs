using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LogTide.SDK.Core;

namespace LogTide.SDK.AI;

/// <summary>Where a span goes: under another span, or (no span id) at the root of a trace.</summary>
internal sealed record AiParent(string TraceId, string? SpanId, bool? Sampled, string? TraceState);

internal sealed record Ambient(string? ConversationId, AiParent? Parent, AiClaim? Claim, CancellationToken? Caller);

/// <summary>Set by the call that a provider hook records inside an outer one.</summary>
internal sealed class AiClaim
{
    public volatile bool Taken;
}

/// <summary>
/// The conversation and parent span of a moment, to be given to work that runs later: a lazy stream or
/// a tool loop sends its requests when it is read, not when it is made. For authors of integrations.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public sealed class AiContext
{
    private static readonly AsyncLocal<Ambient?> Current = new();

    private readonly string? _conversationId;
    private readonly AiParent? _parent;

    private AiContext(string? conversationId, AiParent? parent)
    {
        _conversationId = conversationId;
        _parent = parent;
    }

    /// <summary>The token the application gave to the call being made; null when it is not known.</summary>
    public static CancellationToken? CallerToken => Current.Value?.Caller;

    internal static Ambient? Ambient => Current.Value;

    /// <summary>
    /// The context of now. <paramref name="made"/> is that of the object being used (a service, a
    /// client), and fills what now does not say. With <paramref name="preferMade"/> it wins instead: for
    /// requests that a helper of the object sends on its own.
    /// </summary>
    public static AiContext Capture(AiContext? made = null, bool preferMade = false)
    {
        try
        {
            var ambient = Current.Value;
            var conversation = ambient?.ConversationId;
            var parent = ambient?.Parent ?? ParentOf(null);
            return preferMade
                ? new AiContext(made?._conversationId ?? conversation, made?._parent ?? parent)
                : new AiContext(conversation ?? made?._conversationId, parent ?? made?._parent);
        }
        catch
        {
            return new AiContext(null, null);
        }
    }

    /// <summary>Run <paramref name="action"/> in this context.</summary>
    public T Run<T>(Func<T> action, CancellationToken? caller = null) =>
        In(new Ambient(_conversationId ?? Current.Value?.ConversationId, _parent ?? Current.Value?.Parent,
            Current.Value?.Claim, caller ?? CallerToken), action);

    /// <summary>Every step of the enumeration, and its disposal, runs in this context.</summary>
    public async IAsyncEnumerable<T> Restore<T>(IAsyncEnumerable<T> source, CancellationToken caller = default,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var token = cancellationToken.CanBeCanceled ? cancellationToken : caller;
        var enumerator = Run(() => source.GetAsyncEnumerator(cancellationToken), token);
        try
        {
            while (await Run(() => enumerator.MoveNextAsync(), token).ConfigureAwait(false))
                yield return enumerator.Current;
        }
        finally
        {
            await Run(() => enumerator.DisposeAsync(), token).ConfigureAwait(false);
        }
    }

    /// <summary>The same for a synchronous enumeration.</summary>
    public IEnumerable<T> Restore<T>(IEnumerable<T> source, CancellationToken caller = default)
    {
        var enumerator = Run(source.GetEnumerator, caller);
        try
        {
            while (Run(enumerator.MoveNext, caller))
                yield return enumerator.Current;
        }
        finally
        {
            Run(() => { enumerator.Dispose(); return true; }, caller);
        }
    }

    internal static T In<T>(Ambient? value, Func<T> action)
    {
        var previous = Current.Value;
        Current.Value = value;
        try
        {
            // an async action keeps the value it started with after this returns
            return action();
        }
        finally
        {
            Current.Value = previous;
        }
    }

    /// <summary>The span a call started now would belong to; null when it would start its own trace.</summary>
    internal static AiParent? ParentOf(LogTideScope? given)
    {
        if (given?.SpanId != null) return From(given);

        // an activity nobody records is never exported, so it cannot be a parent
        var activity = Activity.Current;
        if (activity is { IdFormat: ActivityIdFormat.W3C, IsAllDataRequested: true, Recorded: true })
            return new AiParent(activity.TraceId.ToHexString(), activity.SpanId.ToHexString(), true,
                activity.TraceStateString);

        var scope = LogTideScope.Current;
        if (scope?.SpanId != null) return From(scope);
        scope = given ?? scope;
        return scope == null ? null : new AiParent(scope.TraceId, null, null, null);
    }

    private static AiParent From(LogTideScope scope) => new(scope.TraceId, scope.SpanId,
        scope.ActiveSpan?.Sampled ?? true, scope.TraceState);
}
