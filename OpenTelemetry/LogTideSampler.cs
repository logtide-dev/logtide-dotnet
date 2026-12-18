using System.Diagnostics;
using LogTide.SDK.Tracing;
using global::OpenTelemetry.Trace;

namespace LogTide.SDK.OpenTelemetry;

/// <summary>
/// Parent-based sampler: a span with a parent follows the parent's sampled flag; a root span is kept or
/// dropped by its trace id (see <see cref="TraceSampling"/>), and a kept root of a sampled-down trace
/// carries the <c>ot=th:&lt;T&gt;</c> tracestate.
/// </summary>
public sealed class LogTideSampler : Sampler
{
    private readonly double _rate;

    public LogTideSampler(double rate)
    {
        if (double.IsNaN(rate) || rate < 0.0 || rate > 1.0)
            throw new ArgumentOutOfRangeException(nameof(rate), "rate must be between 0.0 and 1.0");
        _rate = rate;
        Description = $"LogTideSampler{{{rate}}}";
    }

    public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
    {
        var parent = samplingParameters.ParentContext;
        if (parent.TraceId != default)
        {
            return (parent.TraceFlags & ActivityTraceFlags.Recorded) != 0
                ? new SamplingResult(SamplingDecision.RecordAndSample)
                : new SamplingResult(SamplingDecision.Drop);
        }

        var keep = TraceSampling.ShouldSample(samplingParameters.TraceId.ToHexString(), _rate, out var traceState);
        if (!keep) return new SamplingResult(SamplingDecision.Drop);
        return traceState == null
            ? new SamplingResult(SamplingDecision.RecordAndSample)
            : new SamplingResult(SamplingDecision.RecordAndSample, traceState);
    }
}
