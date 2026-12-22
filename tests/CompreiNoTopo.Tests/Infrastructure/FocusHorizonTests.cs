using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class FocusHorizonTests
{
    [Fact]
    public void PublishedFocusSnapshotKeeps2028And2029()
    {
        var baseline = new FocusExpectationRow("selic", "Selic", "%", 12.75, 10.75, 9.75, null, 0, "Estável");
        var map = new Dictionary<string, double>
        {
            ["Selic:2026"] = 11.5,
            ["Selic:2027"] = 10.25,
            ["Selic:2028"] = 9.5,
            ["Selic:2029"] = 9.0
        };

        var row = DadosDeMercadoService.ApplyPublishedFocusYears(baseline, map, "Selic");

        Assert.Equal(11.5, row.Y2026);
        Assert.Equal(10.25, row.Y2027);
        Assert.Equal(9.5, row.Y2028);
        Assert.Equal(9.0, row.Y2029);
    }

    [Fact]
    public void Missing2029IsNotCopiedFrom2028()
    {
        var baseline = new FocusExpectationRow("selic", "Selic", "%", 12.75, 10.75, 9.75, 9.1, 0, "Estável");
        var map = new Dictionary<string, double>
        {
            ["Selic:2026"] = 11.5,
            ["Selic:2027"] = 10.25,
            ["Selic:2028"] = 9.5
        };

        var row = DadosDeMercadoService.ApplyPublishedFocusYears(baseline, map, "Selic");

        Assert.Equal(9.5, row.Y2028);
        Assert.Null(row.Y2029);
    }
}
