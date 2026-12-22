using LogTide.SDK.Models;

namespace LogTide.SDK.Transport;

internal sealed class LogTideHttpTransport : ILogTransport, IRawTransport
{
    private static readonly byte[] Prefix = "{\"logs\":["u8.ToArray();
    private static readonly byte[] Suffix = "]}"u8.ToArray();

    private readonly HttpClient _httpClient;

    public LogTideHttpTransport(HttpClient httpClient) => _httpClient = httpClient;

    public int EnvelopeBytes => Prefix.Length + Suffix.Length;

    public Task SendAsync(IReadOnlyList<LogEntry> logs, CancellationToken ct = default) =>
        SendRawAsync(logs.Select(WireFormat.Log).OfType<byte[]>().ToList(), ct);

    public Task SendRawAsync(IReadOnlyList<byte[]> entries, CancellationToken ct = default) =>
        HttpSender.PostAsync(_httpClient, "/api/v1/ingest", Prefix, entries, Suffix, ct);
}
