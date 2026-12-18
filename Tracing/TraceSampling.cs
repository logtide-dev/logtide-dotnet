using System.Globalization;

namespace LogTide.SDK.Tracing;

/// <summary>
/// Trace-id based sampling decision, applied once at the root of a trace.
/// With <c>T = ceil((1 - rate) * 2^56)</c> and <c>R</c> the last 14 hex digits of
/// the trace id, a trace is kept when <c>R &gt;= T</c>.
/// </summary>
public static class TraceSampling
{
    private const double Range = 72057594037927936.0; // 2^56

    /// <summary>
    /// Decides whether a root trace is kept. For <c>0 &lt; rate &lt; 1</c> a kept trace also gets the
    /// <c>ot=th:&lt;T&gt;</c> tracestate that lets LogTide scale the counts.
    /// </summary>
    public static bool ShouldSample(string traceId, double rate, out string? traceState)
    {
        traceState = null;
        if (double.IsNaN(rate) || rate >= 1.0) return true;
        if (rate <= 0.0) return false;

        var threshold = Threshold(rate);
        if (threshold >= (long)Range) return false;
        if (!TryRandomness(traceId, out var r)) return true;
        if (r < threshold) return false;

        traceState = "ot=th:" + ThresholdHex(threshold);
        return true;
    }

    internal static long Threshold(double rate) => (long)Math.Ceiling((1.0 - rate) * Range);

    internal static string ThresholdHex(long threshold)
        => threshold.ToString("x14", CultureInfo.InvariantCulture).TrimEnd('0');

    private static bool TryRandomness(string traceId, out long r)
    {
        r = 0;
        if (traceId == null || traceId.Length != 32) return false;
        return long.TryParse(traceId.AsSpan(18), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out r);
    }
}
