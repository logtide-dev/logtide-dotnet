using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using LogTide.SDK.Core;

namespace LogTide.SDK.AI;

/// <summary>Where a span goes: under another span, or (no span id) at the root of a trace.</summary>
internal sealed record AiParent(string TraceId, string? SpanId, bool? Sampled, string? TraceState);

/// <summary>
/// What is current. <see cref="Captured"/>: it is the context of an earlier call, complete even where it
/// is empty, and <see cref="Surrounding"/> is the parent that was around when it was entered.
/// </summary>
internal sealed record Ambient(string? ConversationId, AiParent? Parent, AiClaim? Claim, CancellationToken? Caller,
    bool Captured = false, AiParent? Surrounding = null);

/// <summary>
/// The request an outer recorder is following. A call recorded inside takes it over only when it is that
/// request: the same operation, the same text, and not made by a tool.
/// </summary>
internal sealed class AiClaim(string operation, string? text, Func<object?>? toolExecution)
{
    private readonly object? _execution = toolExecution?.Invoke();

    public volatile bool Taken;

    /// <summary>Whether the latest call that took the request over failed.</summary>
    public volatile bool Failed;

    public bool IsSameRequest(string other, AiCallInfo info)
    {
        if (other != operation || !ReferenceEquals(toolExecution?.Invoke(), _execution)) return false;
        return text == null || info.CarriesText?.Invoke(text) == true
            || info.InputMessages?.Any(m => m?.Parts.Any(p => p?.Holds(text) == true) == true) == true;
    }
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

    /// <summary>The context of now, to be taken when the application makes a call, never earlier.</summary>
    public static AiContext Capture()
    {
        try
        {
            var ambient = Current.Value;
            return new AiContext(ambient?.ConversationId, ParentFor(null));
        }
        catch
        {
            return new AiContext(null, null);
        }
    }

    /// <summary>
    /// Run <paramref name="action"/> in this context, and in this one only: what it lacks is not taken
    /// from whoever happens to be running it.
    /// </summary>
    public T Run<T>(Func<T> action, CancellationToken? caller = null) =>
        In(new Ambient(_conversationId, _parent, Current.Value?.Claim, caller ?? CallerToken,
            Captured: true, Surrounding: ParentOf(null)), action);

    /// <summary>
    /// The parent of a call started now: the scope given, then that of the captured context, unless a
    /// span was started inside it, then whatever is current.
    /// </summary>
    internal static AiParent? ParentFor(LogTideScope? given)
    {
        var ambient = Current.Value;
        if (given?.SpanId != null || ambient is not { Captured: true } || !Equals(ParentOf(null), ambient.Surrounding))
            return ParentOf(given);
        return ambient.Parent ?? (given == null ? null : new AiParent(given.TraceId, null, null, null));
    }

    /// <summary>
    /// Every step of the enumeration, and its disposal, runs in this context. An object that is kept and
    /// enumerated again sends a new request, which belongs to the context of that moment.
    /// </summary>
    public IAsyncEnumerable<T> Restore<T>(IAsyncEnumerable<T> source, CancellationToken caller = default) =>
        Restore(source, caller, new StrongBox<int>(), default);

    private async IAsyncEnumerable<T> Restore<T>(IAsyncEnumerable<T> source, CancellationToken caller,
        StrongBox<int> used, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var context = Interlocked.Exchange(ref used.Value, 1) == 0 ? this : Capture();
        var token = cancellationToken.CanBeCanceled ? cancellationToken : caller;
        var enumerator = context.Run(() => source.GetAsyncEnumerator(cancellationToken), token);
        try
        {
            while (await context.Run(() => enumerator.MoveNextAsync(), token).ConfigureAwait(false))
                yield return enumerator.Current;
        }
        finally
        {
            await context.Run(() => enumerator.DisposeAsync(), token).ConfigureAwait(false);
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

    internal static void Set(Ambient? value) => Current.Value = value;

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
