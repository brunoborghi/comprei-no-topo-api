using System.Net;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Synthetic snapshots written by the last pre-retirement build (b4e1576).
// The directory and HTTP client are isolated from any developer's real cache.
public sealed class HistoricalFilesTests
{
    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static readonly string[] Families =
    [
        "financial-statements-10y", "dividends-5y", "corporate-actions-10y", "macro-indicators-10y",
        "yield-curves-10y", "investor-flow-5y", "quotes-5y", "ibov-composition-10y"
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingFilesAndManifestAloneNeverInventCoverage(bool manifestOnly)
    {
        var directory = Directory.CreateTempSubdirectory("cnt-e03-");
        try
        {
            if (manifestOnly)
                File.Copy(Path.Combine(Fixture, "manifest.json"), Path.Combine(directory.FullName, "manifest.json"));
            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var offline = new Offline();
            var service = new DadosDeMercadoService(directory.FullName, new StubHttpClientFactory(offline), cache);
            Assert.Equal(manifestOnly ? 8 : 0, service.LoadedDumpsCount);
            Assert.Empty(service.GetDumpEventTickers());
            Assert.Empty(service.GetCorporateEventsForTicker("DEMO3"));
            Assert.Null(await service.GetCvmFinancialsAsync("DEMO3", default));
            // Large issuers once received estimated statements when no source answered.
            Assert.Null(await service.GetCvmFinancialsAsync("PETR4", default));
            var macro = await service.GetMacroAsync(default);
            Assert.Empty(macro.YieldCurves);
            Assert.Null(macro.CurrentRates.SelicPct);
            Assert.Equal(0, (await service.GetInvestorFlowAsync("30d", default)).SessionCount);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Infrastructure", "HistoricalFiles");

    [Fact]
    public async Task EightFamiliesPreserveThePreRetirementProjectionInMemoryAndOnRestart()
    {
        for (var restart = 0; restart < 2; restart++)
        {
            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var offline = new Offline();
            var service = new DadosDeMercadoService(Fixture, new StubHttpClientFactory(offline), cache);
            var status = service.GetDumpStatus();
            Assert.Equal(Families, status.Datasets.Select(x => x.Key));
            Assert.Equal(8, status.LoadedCount);
            Assert.Equal(8, status.TotalRecordsIndexed);
            Assert.All(status.Datasets, x => Assert.Equal(1, x.RecordCount));
            // Quotes and index composition populated the manifest only.
            Assert.All(status.Datasets.Where(x => x.Key is "quotes-5y" or "ibov-composition-10y"),
                x => Assert.Equal(0, x.BytesStored));
            await VerifySeries(service);
            await VerifySeries(service);
        }
    }

    private static async Task VerifySeries(DadosDeMercadoService service)
    {
        var financial = await service.GetCvmFinancialsAsync("DEMO3", default);
        Assert.NotNull(financial);
        Assert.Equal("dump", financial.Source);
        Assert.Equal(1.5, Assert.Single(financial.CashFlows).FreeCashFlowBn);

        Assert.Equal("DEMO3", Assert.Single(service.GetDumpEventTickers()));
        var events = service.GetCorporateEventsForTicker("demo3.SA");
        Assert.Equal(2, events.Count);
        Assert.Equal("3:1", Assert.Single(events, e => e.Kind == "split").SplitRatio);
        var jcp = Assert.Single(events, e => e.Kind == "jcp");
        Assert.Equal(0.25, jcp.AmountPerShare);
        Assert.Equal("2025-02-10", jcp.PaymentDate);
        var calendar = MarketCalendarService.SelectEvents(events.Concat(events).Select(MarketCalendarService.Corporate),
            new DateOnly(2025, 2, 1), new DateOnly(2025, 3, 31), null, false);
        Assert.Equal(2, calendar.Count);
        Assert.Equal("2025-02-10", calendar[0].Date);
        Assert.All(calendar, e => Assert.Equal("dadosdemercado", e.Source));

        var macro = await service.GetMacroAsync(default);
        Assert.Equal(new MacroCurrentRates(11.5, 11.4, 4, 5.25), macro.CurrentRates);
        var curve = Assert.Single(macro.YieldCurves);
        Assert.Equal(12, curve.MaturityMonths);
        Assert.Equal("2025-04-29", curve.Provenance?.ReferenceDate);
        var flow = await service.GetInvestorFlowAsync("30d", default);
        Assert.Equal("dump", flow.Source);
        Assert.Equal(1, flow.SessionCount);
        Assert.False(flow.Complete);
        Assert.Equal(new InvestorFlowPoint("2025-04-29", 5, -2, -3, 0), Assert.Single(flow.Series));
    }
}
