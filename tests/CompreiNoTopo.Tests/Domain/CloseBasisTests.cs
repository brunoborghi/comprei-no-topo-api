using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class CloseBasisTests
{
    private static Dictionary<string, double> Closes(double before, double after) =>
        new() { ["2025-02"] = before, ["2025-03"] = after };

    private static (DateOnly, double)[] Event(double factor) => [(new DateOnly(2025, 3, 14), factor)];

    [Theory]
    [InlineData(51.5, 17.54, 3, false, "raw")]
    [InlineData(112, 9.68, 10, false, "raw")]
    [InlineData(109.37, 116.64, 20, true, "adjusted")]
    [InlineData(32.9, 23.65, 0.1, true, "adjusted")]
    [InlineData(3.4, 23.65, 0.1, false, "raw")]
    public void TheMoveAroundTheEventTellsTheBasis(double before, double after, double factor, bool brazilian, string basis) =>
        Assert.Equal(basis, CloseBasis.Resolve(Closes(before, after), Event(factor), brazilian));

    [Fact]
    public void WithoutATestableEventTheExchangeDecides()
    {
        Assert.Equal(CloseBasis.Raw, CloseBasis.Resolve(Closes(10, 10), [], brazilian: true));
        Assert.Equal(CloseBasis.Adjusted, CloseBasis.Resolve(Closes(10, 10), [], brazilian: false));
        // A ten percent bonus is smaller than an ordinary monthly move.
        Assert.Equal(CloseBasis.Raw, CloseBasis.Resolve(Closes(11, 10), Event(1.1), brazilian: true));
        Assert.Equal(CloseBasis.Adjusted, CloseBasis.Resolve(null, Event(3), brazilian: false));
        // No close in the month before the event.
        Assert.Equal(CloseBasis.Adjusted, CloseBasis.Resolve(new Dictionary<string, double> { ["2025-03"] = 5 }, Event(3), brazilian: false));
        // The move matches neither reading.
        Assert.Equal(CloseBasis.Raw, CloseBasis.Resolve(Closes(10, 6), Event(3), brazilian: true));
    }

    [Fact]
    public void DisagreeingEventsLeaveTheBasisUnknown()
    {
        var closes = new Dictionary<string, double> { ["2025-02"] = 15, ["2025-03"] = 5, ["2025-07"] = 5, ["2025-08"] = 5 };
        Assert.Equal(CloseBasis.Unknown, CloseBasis.Resolve(closes,
            [(new DateOnly(2025, 3, 14), 3), (new DateOnly(2025, 8, 4), 2)], brazilian: true));
    }
}
