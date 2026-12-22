using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LogTide.SDK.Internal;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.Transport;

/// <summary>
/// Sends spans as OTLP/JSON (camelCase keys, 64-bit values as decimal strings)
/// to <c>/v1/otlp/traces</c>.
/// </summary>
internal sealed class OtlpHttpTransport : ISpanTransport, IRawTransport
{
    private readonly HttpClient _httpClient;
    private readonly string _serviceName;
    private readonly string? _environment;
    private readonly string? _release;
    private readonly string _hostname;

    public OtlpHttpTransport(HttpClient httpClient, ClientOptions options)
    {
        _httpClient = httpClient;
        _serviceName = options.ServiceName;
        _environment = options.Environment;
        _release = options.Release;
        _hostname = options.HostnameOrDefault;
    }

    public Task SendSpansAsync(IReadOnlyList<Span> spans, CancellationToken ct = default) =>
        SendRawAsync(spans.Select(WireFormat.Span).OfType<byte[]>().ToList(), ct);

    public Task SendRawAsync(IReadOnlyList<byte[]> entries, CancellationToken ct = default)
    {
        var (prefix, suffix) = Envelope();
        return HttpSender.PostAsync(_httpClient, "/v1/otlp/traces", prefix, entries, suffix, ct);
    }

    public int EnvelopeBytes
    {
        get
        {
            var (prefix, suffix) = Envelope();
            return prefix.Length + suffix.Length;
        }
    }

    internal string BuildPayload(IReadOnlyList<Span> spans)
    {
        var (prefix, suffix) = Envelope();
        var entries = spans.Select(WireFormat.Span).OfType<byte[]>().Select(Encoding.UTF8.GetString);
        return Encoding.UTF8.GetString(prefix) + string.Join(",", entries) + Encoding.UTF8.GetString(suffix);
    }

    // the body around the spans: everything up to the opening of their array, and what closes it
    private (byte[] Prefix, byte[] Suffix) Envelope()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("resourceSpans");
            w.WriteStartObject();

            w.WriteStartObject("resource");
            w.WriteStartArray("attributes");
            WriteAttribute(w, "service.name", _serviceName);
            if (!string.IsNullOrEmpty(_release)) WriteAttribute(w, "service.version", _release);
            if (!string.IsNullOrEmpty(_environment)) WriteAttribute(w, "deployment.environment", _environment);
            if (!string.IsNullOrEmpty(_hostname)) WriteAttribute(w, "host.name", _hostname);
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteStartArray("scopeSpans");
            w.WriteStartObject();
            w.WriteStartObject("scope");
            w.WriteString("name", SdkInfo.PackageName);
            w.WriteString("version", SdkInfo.Version);
            w.WriteEndObject();
            w.WriteStartArray("spans");
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndArray();

            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        var json = buffer.WrittenSpan;
        var split = json.LastIndexOf("[]"u8) + 1;
        return (json[..split].ToArray(), json[split..].ToArray());
    }

    private static string Text(object value)
    {
        try { return Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""; }
        catch { return "[unreadable]"; }
    }

    internal static void WriteSpan(Utf8JsonWriter w, Span s)
    {
        w.WriteStartObject();
        w.WriteString("traceId", s.TraceId);
        w.WriteString("spanId", s.SpanId);
        if (!string.IsNullOrEmpty(s.ParentSpanId)) w.WriteString("parentSpanId", s.ParentSpanId);
        if (!string.IsNullOrEmpty(s.TraceState)) w.WriteString("traceState", s.TraceState);
        w.WriteString("name", s.Name);
        w.WriteNumber("kind", (int)s.Kind);
        w.WriteString("startTimeUnixNano", s.StartUnixNano.ToString(CultureInfo.InvariantCulture));
        w.WriteString("endTimeUnixNano", s.EndUnixNano.ToString(CultureInfo.InvariantCulture));

        w.WriteStartArray("attributes");
        WriteAttributes(w, s.Attributes);
        w.WriteEndArray();

        w.WriteStartArray("events");
        foreach (var e in s.Events)
        {
            w.WriteStartObject();
            w.WriteString("timeUnixNano", Span.ToUnixNano(e.Timestamp).ToString(CultureInfo.InvariantCulture));
            w.WriteString("name", e.Name);
            w.WriteStartArray("attributes");
            WriteAttributes(w, e.Attributes);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("links");
        foreach (var l in s.Links)
        {
            if (l == null) continue;
            w.WriteStartObject();
            w.WriteString("traceId", l.TraceId);
            w.WriteString("spanId", l.SpanId);
            w.WriteStartArray("attributes");
            WriteAttributes(w, l.Attributes);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartObject("status");
        w.WriteNumber("code", (int)s.Status);
        if (!string.IsNullOrEmpty(s.StatusMessage)) w.WriteString("message", s.StatusMessage);
        w.WriteEndObject();

        w.WriteEndObject();
    }

    private static void WriteAttributes(Utf8JsonWriter w, Dictionary<string, object?> attributes)
    {
        foreach (var kv in attributes)
        {
            if (kv.Value == null) continue;
            WriteAttribute(w, kv.Key, kv.Value);
        }
    }

    private static void WriteAttribute(Utf8JsonWriter w, string key, object value, int depth = 0)
    {
        w.WriteStartObject();
        w.WriteString("key", key);
        w.WritePropertyName("value");
        WriteAnyValue(w, value, depth);
        w.WriteEndObject();
    }

    private static void WriteAnyValue(Utf8JsonWriter w, object value, int depth)
    {
        // a list that holds itself would never end
        if (depth > 16) value = "[circular]";
        w.WriteStartObject();
        switch (value)
        {
            case string s:
                w.WriteString("stringValue", s);
                break;
            case bool b:
                w.WriteBoolean("boolValue", b);
                break;
            case sbyte or byte or short or ushort or int or uint:
                w.WriteString("intValue", Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                break;
            // past 2^53 a reader would round the number
            case long l when l is > (1L << 53) or < -(1L << 53):
                w.WriteString("stringValue", l.ToString(CultureInfo.InvariantCulture));
                break;
            case long l:
                w.WriteString("intValue", l.ToString(CultureInfo.InvariantCulture));
                break;
            case ulong u when u <= 1UL << 53:
                w.WriteString("intValue", u.ToString(CultureInfo.InvariantCulture));
                break;
            case System.Runtime.CompilerServices.ITuple tuple:
                w.WriteStartObject("arrayValue");
                w.WriteStartArray("values");
                for (var i = 0; i < tuple.Length; i++)
                    if (tuple[i] is { } part) WriteAnyValue(w, part, depth + 1);
                w.WriteEndArray();
                w.WriteEndObject();
                break;
            case float or double or decimal:
                var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d))
                    w.WriteString("stringValue", d.ToString(CultureInfo.InvariantCulture));
                else
                    w.WriteNumber("doubleValue", d);
                break;
            case IEnumerable seq when value is not IDictionary:
                w.WriteStartObject("arrayValue");
                w.WriteStartArray("values");
                foreach (var item in seq)
                {
                    if (item == null) continue;
                    WriteAnyValue(w, item, depth + 1);
                }
                w.WriteEndArray();
                w.WriteEndObject();
                break;
            default:
                w.WriteString("stringValue", Text(value));
                break;
        }
        w.WriteEndObject();
    }
}
