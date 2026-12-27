using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Application.DTOs;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class BenchmarkHistoryTests
{
    [Fact]
    public void IfixChecksCalendarAndIgnoresRelativePerformanceAndCurrentMonth()
    {
        var months = "Jan Fev Mar Abr Mai Jun Jul Ago Set Out Nov Dez".Split(' ');
        var html = "<tr><th>ANO</th><th></th>" + string.Concat(months.Select(m => $"<th>{m}</th>")) +
            "<th>No ano</th><th>Acumulado</th></tr><tr><td>2025</td><td><span>IFIX - Índice</span></td>" +
            "<td><span>-1,25%</span><span>3,00</span></td><td>-</td><td>0,00%</td>" +
            string.Concat(Enumerable.Repeat("<td>2,32%</td>", 11)) + "</tr>";
        var result = CompreiNoTopo.Infrastructure.Intelligence.IfixHistory.Parse(html, new(2025, 4, 3));
        Assert.Equal(2, result.Count);
        Assert.Equal(-1.25m, result["2025-01"]);
        Assert.Equal(0m, result["2025-03"]);
        Assert.Empty(CompreiNoTopo.Infrastructure.Intelligence.IfixHistory.Parse(html.Replace("Jan", "Fev"), new(2025, 4, 3)));
    }

    [Fact]
    public void MonthlyUsesLastCloseAndNeverBridgesGapsOrCountsOpenMonth()
    {
        static CandleBar Bar(int month, int day, double close) => new(
            new DateTimeOffset(2025, month, day, 14, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(),
            close, close, close, close, 0);
        var result = BenchmarkHistory.Monthly([
            Bar(2,28,110), Bar(1,31,100), Bar(1,30,90), Bar(3,10,50),
            Bar(4,30,80), Bar(5,30,60), Bar(6,30,70)
        ], new(2025, 6, 30));
        Assert.Equal(2, result.Count);
        Assert.Equal(10m, result["2025-02"]);
        Assert.Equal(-25m, result["2025-05"]);
    }
}
