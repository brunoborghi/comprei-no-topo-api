using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using static CompreiNoTopo.Infrastructure.Intelligence.DadosDeMercadoService;
using static CompreiNoTopo.Infrastructure.Market.MarketProxyService;
using Xunit;
namespace CompreiNoTopo.Tests.Infrastructure;

public class MarketFreshnessTests
{
    const string Now = "2026-12-22T13:00:00Z";
    [Theory]
    [InlineData("1d", 100d, 0, null, 10d)]
    [InlineData("1d", 100d, 0, 125d, -12d)]
    [InlineData("1d", null, 0, null, null)]
    [InlineData("1d", 0d, 0, null, null)]
    [InlineData("1d", 100d, -86400, null, null)]
    [InlineData("1h", 100d, 0, null, null)]
    public void QuoteUsesPriorDailyCloseOnly(string interval, double? previous, int lastOffset,
        double? explicitClose, double? expected)
    {
        var trade = DateTimeOffset.Parse(Now).ToUnixTimeSeconds();
        var meta = JsonSerializer.SerializeToElement(new
        {
            dataGranularity = interval,
            regularMarketTime = trade,
            regularMarketPrice = 110,
            exchangeTimezoneName = "America/Sao_Paulo",
            chartPreviousClose = 78,
            regularMarketPreviousClose = explicitClose,
            marketState = "CLOSED"
        });
        var chart = JsonSerializer.SerializeToElement(new
        {
            timestamp = new[] { trade - 345600, trade - 86400, trade + lastOffset },
            indicators = new { quote = new[] { new { close = new double?[] { 99, previous, 110 } } } }
        });
        var stamped = Stamp(new LiveQuoteEntry("XYZ3", 110, null, "BRL", "yahoo", Now), meta, chart);
        Assert.Equal(expected, stamped.ChangePct);
        Assert.Equal(expected.HasValue ? explicitClose ?? previous : null, stamped.Clock!.PreviousClose);
        Assert.False(stamped.Clock.Operational);
    }

    [Fact]
    public void DailyBasisAndSession()
    {
        Assert.Null(Change(10, null));
        Assert.Null(Change(10, 0));
        Assert.Equal(0d, Change(10, 10));
        var data = JsonSerializer.SerializeToElement(new { regularMarketTime = Now, marketState = "REGULAR" });
        Assert.True(Clock(data, "yahoo", Now, null).Operational);
        Assert.False(Clock(JsonSerializer.SerializeToElement(new { regularMarketTime = Now }), "yahoo", Now, null).Operational);
        var t = DateTimeOffset.Parse(Now).ToUnixTimeSeconds();
        var chart = JsonSerializer.SerializeToElement(new { regularMarketTime = t, currentTradingPeriod = new { regular = new { start = t - 1, end = t + 60 } } });
        Assert.True(Clock(chart, "yahoo", Now, null).Operational);
        Assert.False(Clock(chart, "yahoo", "2026-12-22T13:01:00Z", null).Operational);
        Assert.False(Clock(data, "reference", Now, 10).Operational);
        Assert.False(Clock(JsonSerializer.SerializeToElement(new { }), "yahoo", Now, 10).Operational);
        Assert.False(Clock(JsonSerializer.SerializeToElement(new { regularMarketTime = Now, marketState = "CLOSED" }), "yahoo", Now, 10).Operational);
    }

    [Fact]
    public void FocusDoesNotFillMissingWeeks()
    {
        var data = JsonSerializer.SerializeToElement(new[] { "01", "02", "09", "22" }.Select(day => new { Indicador = "IPCA", Mediana = double.Parse(day), DataReferencia = "2032", Data = "2026-12-" + day, baseCalculo = 0 }));
        var row = Assert.Single(PublishedWeeks(data, Now));
        Assert.Equal(new double[] { 2, 9, 22 }, row.Weekly![2032].Select(x => x.Median));
        Assert.Null(row.Y2026);
        var snapshot = new MacroSnapshotPayload("mixed", Now, "", new(null, null, null, null), [row], [], []);
        var json = JsonSerializer.SerializeToElement(snapshot, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(2032, json.GetProperty("focusYears")[0].GetInt32());
        Assert.Equal(3, json.GetProperty("focus")[0].GetProperty("weekly").GetProperty("2032").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("currentRates").GetProperty("selicPct").ValueKind);
    }

    [Fact]
    public void MergeAndRollbackPreserveIndependentClocks()
    {
        var old = RateStamp("dump", "daily", "2026-11-10", "2026-11-11T13:00:00Z");
        var fresh = RateStamp("sgs", "daily", "2026-12-22", Now);
        MacroSnapshotPayload saved = new("dump", old.CollectedAt, "", new(8, 9, null, null), [], [new(12, "1a", 10, 4, 6) { Provenance = old }], []) { RateSources = new() { ["selicPct"] = old, ["cdiPct"] = old } };
        MacroSnapshotPayload current = new("sgs", Now, "", new(10, null, null, null), [], [new(24, "2a", 9, 4, 5) { Provenance = fresh }], []) { RateSources = new() { ["selicPct"] = fresh } };
        var result = Merge(current, saved);
        Assert.Equal(10d, result.CurrentRates.SelicPct);
        Assert.Null(result.CurrentRates.UsdBrl);
        Assert.Equal(old.CollectedAt, result.RateSources!["cdiPct"].CollectedAt);
        Assert.Equal("retained", result.YieldCurves[0].Provenance!.State);
        Assert.Equal(fresh, result.YieldCurves[1].Provenance);
        var rollback = Merge(current with { RateSources = null, YieldCurves = [] }, result);
        Assert.Equal("retained", rollback.RateSources!["selicPct"].State);
        Assert.Equal(10d, rollback.CurrentRates.SelicPct);
    }

    [Fact]
    public void FlowUsesCalendarSlotsAndDoesNotBorrowPreviousBalances()
    {
        var days = Enumerable.Range(0, 505).Select(i => new DateOnly(2024, 1, 1).AddDays(i)
            .ToString("yyyy-MM-dd")).ToList();
        var rows = days.Select((d, i) => new InvestorFlowPoint(d, i < 253 ? 10 : 1, 0, 0, 0)).ToList();
        var gaps = days.GetRange(300, 9);
        var current = FlowWindow("b3_bdi", "12m", Now, rows.Where(r => !gaps.Contains(r.Date)).ToList(), gaps);
        Assert.False(current.Complete);
        Assert.Equal(243, current.SessionCount);
        Assert.Equal(243d, current.TotalsMn.ForeignMn);
        Assert.Null(current.PreviousTotalsMn);
        var previous = FlowWindow("b3_bdi", "12m", Now, rows.Where(r => r.Date != days[1]).ToList(), [days[1]]);
        Assert.True(previous.Complete);
        Assert.Equal(252d, previous.TotalsMn.ForeignMn);
        Assert.Null(previous.PreviousTotalsMn);
        var filled = FlowWindow("b3_bdi", "12m", Now, rows, gaps);
        Assert.Equal(2520d, filled.PreviousTotalsMn!.ForeignMn);
    }

    [Theory]
    [InlineData("5y")]
    [InlineData("12m")]
    public void InvestorTotalsKeepDailyThousandsAcrossBars(string range)
    {
        var result = FlowWindow("b3_bdi", range, Now,
            [new("2025-12-30", .049, -.030, -.017, -.002), new("2026-01-02", .049, -.030, -.017, -.002)]);
        Assert.Equal(new InvestorFlowTotals(.098, -.060, -.034, -.004), result.TotalsMn);
        Assert.Equal(2, result.Series.Count);
        Assert.All(result.Series, p => Assert.Equal(.049, p.ForeignMn));
    }

    [Fact]
    public void FlowRejectsPartialOrDifferentFrequencies()
    {
        var rows = Enumerable.Range(0, 44).Select(i => new InvestorFlowPoint(new DateOnly(2026, 1, 1).AddDays(i).ToString("yyyy-MM-dd"), 1, 2, 3, 4)).ToList();
        var result = FlowWindow("dump", "30d", Now, rows);
        Assert.Equal(22d, result.TotalsMn.ForeignMn);
        Assert.Equal(result.TotalsMn, result.PreviousTotalsMn);
        Assert.Null(FlowWindow("dump", "30d", Now, rows[..43]).PreviousTotalsMn);
        Assert.Null(CompareFlow(result, result with { Frequency = "year" }));
        Assert.Equal(0d, CompareFlow(result, result));
    }
    sealed class Fixture : HttpMessageHandler, IHttpClientFactory
    {
        public bool Offline;
        public HttpClient CreateClient(string name) => new(this, false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var csv = "tipo;vencimento;base;taxa;venda;pu;puVenda\nTesouro Selic;01/01/2030;20/12/2026;0,1;0;100;0\nTesouro Selic;01/01/2030;21/12/2026;0,1;0;110;0\nTesouro Selic;01/01/2031;21/12/2026;0,2;0;120;0\nTesouro Selic;01/01/2020;21/12/2026;0,2;0;130;0";
            return Task.FromResult(Offline || request.RequestUri!.AbsolutePath.Contains("package_show") ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage() { Content = new StringContent(csv) });
        }
    }

    [Fact]
    public async Task TreasurySeparatesMaturitiesAndRetainsOriginalClock()
    {
        using var fixture = new Fixture();
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var service = new CompreiNoTopo.Infrastructure.Intelligence.DadosDeMercadoService(fixture, cache);
        var result = await service.GetTreasuryAsync(default);
        Assert.Equal("tesouro_transparente", result.Source);
        Assert.Equal(2, result.Bonds.Select(b => b.MaturityDate).Distinct().Count());
        Assert.All(result.Bonds, b => { Assert.Equal("buy", b.PriceKind); Assert.Equal("2026-12-21", b.Provenance!.ReferenceDate); });
        fixture.Offline = true;
        cache.Remove("gov:tesouro_transparente");
        cache.Remove("ddm:treasury");
        var prior = await service.GetTreasuryAsync(default);
        Assert.Equal(result.UpdatedAt, prior.UpdatedAt);
        Assert.All(prior.Bonds, b => Assert.Equal("retained", b.Provenance!.State));
    }
}
