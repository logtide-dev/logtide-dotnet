using System.Buffers;
using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using LogTide.SDK.Core;
using LogTide.SDK.Internal;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.Transport;

/// <summary>
/// Each entry is serialised on its own as it is captured, so that one that cannot be costs no other.
/// </summary>
internal static class WireFormat
{
    private const int MaxDepth = 32;

    /// <summary>The JSON of one log entry, or null when nothing of it can be written.</summary>
    public static byte[]? Log(LogEntry entry)
    {
        try
        {
            var wire = SerializableLogEntry.FromLogEntry(entry);
            byte[] json;
            try
            {
                json = JsonSerializer.SerializeToUtf8Bytes(wire, JsonConfig.Options);
            }
            catch
            {
                // a cycle, or a value JSON has no form for
                wire.Metadata = wire.Metadata == null ? null : (Dictionary<string, object?>?)Safe(wire.Metadata, new(ReferenceEqualityComparer.Instance), 0);
                json = JsonSerializer.SerializeToUtf8Bytes(wire, JsonConfig.Options);
            }
            return EntryTrimmer.Trim(json);
        }
        catch
        {
            return null;
        }
    }

    private static object? Safe(object? value, HashSet<object> open, int depth)
    {
        try
        {
            switch (value)
            {
                // the serialiser's converters write large integers as strings
                case null or string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong
                    or decimal or BigInteger:
                    return value;
                case float f when float.IsFinite(f):
                    return f;
                case double d when double.IsFinite(d):
                    return d;
                case float or double:
                    return Convert.ToString(value, CultureInfo.InvariantCulture);
                case Exception e:
                    return LogTideClient.SerializeException(e);
                case ITuple tuple:
                    return Enumerable.Range(0, tuple.Length).Select(i => Safe(tuple[i], open, depth + 1)).ToList();
                case IDictionary or IEnumerable<KeyValuePair<string, object?>> or IEnumerable:
                    if (depth >= MaxDepth || !open.Add(value)) return "[circular]";
                    try
                    {
                        if (value is IEnumerable<KeyValuePair<string, object?>> pairs)
                            return pairs.ToDictionary(p => p.Key, p => Safe(p.Value, open, depth + 1));
                        if (value is IDictionary map)
                        {
                            var copy = new Dictionary<string, object?>();
                            foreach (DictionaryEntry pair in map)
                                copy[Convert.ToString(pair.Key, CultureInfo.InvariantCulture) ?? ""] =
                                    Safe(pair.Value, open, depth + 1);
                            return copy;
                        }
                        return ((IEnumerable)value).Cast<object?>().Select(v => Safe(v, open, depth + 1)).ToList();
                    }
                    finally
                    {
                        open.Remove(value);
                    }
                default:
                    return JsonSerializer.SerializeToElement(value, value.GetType(), JsonConfig.Options);
            }
        }
        catch
        {
            return "[unreadable]";
        }
    }

    /// <summary>The OTLP JSON of one span, or null when it cannot be written.</summary>
    public static byte[]? Span(Span span)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
                OtlpHttpTransport.WriteSpan(writer, span);
            return buffer.WrittenSpan.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
