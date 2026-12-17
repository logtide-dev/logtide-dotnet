using LogTide.SDK.Tracing;
using Xunit;

namespace LogTide.SDK.Tests.Tracing;

public class TraceSamplingTests
{
    private static string Id(string last14) => "4bf92f3577b34da6a3" + last14;

    [Fact]
    public void RateOneKeepsEverythingWithoutTraceState()
    {
        Assert.True(TraceSampling.ShouldSample(Id("00000000000000"), 1.0, out var ts));
        Assert.Null(ts);
    }

    [Fact]
    public void RateZeroKeepsNothing()
        => Assert.False(TraceSampling.ShouldSample(Id("ffffffffffffff"), 0.0, out _));

    [Fact]
    public void HalfRateUsesThresholdBoundaryAndSetsTraceState()
    {
        Assert.False(TraceSampling.ShouldSample(Id("7fffffffffffff"), 0.5, out _));
        Assert.True(TraceSampling.ShouldSample(Id("80000000000000"), 0.5, out var ts));
        Assert.Equal("ot=th:8", ts);
    }

    [Fact]
    public void QuarterRateTraceStateTrimsTrailingZeros()
    {
        Assert.True(TraceSampling.ShouldSample(Id("ffffffffffffff"), 0.25, out var ts));
        Assert.Equal("ot=th:c", ts);
    }

    [Fact]
    public void ThresholdKeepsFullPrecisionWhenNotRound()
    {
        // 1 - 0.1 = 0.9 is not exact in binary, so the threshold has many significant digits
        Assert.True(TraceSampling.ShouldSample(Id("ffffffffffffff"), 0.1, out var ts));
        Assert.Matches(@"^ot=th:[0-9a-f]{1,14}$", ts!);
        Assert.False(ts!.EndsWith("0"));
    }
}
