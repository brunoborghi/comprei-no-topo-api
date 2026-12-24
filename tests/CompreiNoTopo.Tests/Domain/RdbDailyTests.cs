using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class RdbDailyTests
{
    [Fact]
    public void AccruesBeforeFlowsAndKeepsSubcentPrecision()
    {
        var opening = RdbDaily.Close(0, 10, 0, .05m, 100, out var gap);
        Assert.False(gap);
        Assert.Equal(10m, opening);
        var first = RdbDaily.Close(opening, 5, 4, .05m, 100, out gap);
        Assert.False(gap);
        Assert.Equal(11.005m, first);
        Assert.Equal(11.011603m, RdbDaily.Close(first, 0, 0, .05m, 120, out gap));
        Assert.False(gap);
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(12, true)]
    public void FlagsOnlyOverdrawnRedemptions(int sale, bool expected)
    {
        Assert.Equal(0m, RdbDaily.Close(10, 1, sale, 0, 100, out var gap));
        Assert.Equal(expected, gap);
    }

    [Fact]
    public void RejectsSignedRedemption()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RdbDaily.Close(10, 0, -1, 0, 100, out _));
    }
}
