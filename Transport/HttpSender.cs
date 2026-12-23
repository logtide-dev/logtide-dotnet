using System.Net.Http.Headers;
using LogTide.SDK.Exceptions;

namespace LogTide.SDK.Transport;

internal static class HttpSender
{
    /// <summary>An endpoint under the configured address, whose path prefix is kept.</summary>
    public static Uri Endpoint(HttpClient client, string path)
    {
        if (client.BaseAddress == null) return new Uri(path, UriKind.Relative);
        var root = client.BaseAddress.GetLeftPart(UriPartial.Path).TrimEnd('/');
        // an address given with the ingestion path on it is not doubled
        if (root.EndsWith("/api/v1/ingest", StringComparison.OrdinalIgnoreCase))
            root = root[..^"/api/v1/ingest".Length];
        return new Uri(root + path);
    }

    /// <summary>POST a JSON body of prefix, entries and suffix.</summary>
    public static async Task PostAsync(HttpClient client, string path, byte[] prefix, IReadOnlyList<byte[]> entries,
        byte[] suffix, CancellationToken ct)
    {
        var body = new MemoryStream(prefix.Length + suffix.Length + entries.Sum(e => e.Length + 1));
        body.Write(prefix);
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) body.WriteByte((byte)',');
            body.Write(entries[i]);
        }
        body.Write(suffix);

        using var content = new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        using var response = await client.PostAsync(Endpoint(client, path), content, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;

        var retry = response.Headers.RetryAfter;
        var wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
        throw new ApiException((int)response.StatusCode,
            await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))
        {
            RetryAfterMs = wait is { } w && w > TimeSpan.Zero ? (int)Math.Min(w.TotalMilliseconds, int.MaxValue) : null,
        };
    }
}
