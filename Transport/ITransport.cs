using LogTide.SDK.Models;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.Transport;

internal interface ILogTransport
{
    Task SendAsync(IReadOnlyList<LogEntry> logs, CancellationToken ct = default);
}

internal interface ISpanTransport
{
    Task SendSpansAsync(IReadOnlyList<Span> spans, CancellationToken ct = default);
}

/// <summary>A transport that sends entries already serialised.</summary>
internal interface IRawTransport
{
    /// <summary>The bytes of a request body that are not entries or the commas between them.</summary>
    int EnvelopeBytes { get; }

    Task SendRawAsync(IReadOnlyList<byte[]> entries, CancellationToken ct = default);
}
