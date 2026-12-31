using System.Net;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Application;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class FallbackRatesTests
{
    /// Only the series asked for answers. The others fail, as a source that is down.
    private sealed class CentralBank(params (int Series, string Value)[] known) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            foreach (var (series, value) in known)
                if (request.RequestUri!.AbsolutePath.Contains($"bcdata.sgs.{series}/"))
                    return Task.FromResult(new HttpResponseMessage
                    {
                        Content = new StringContent($$"""[{"data":"{{DateTime.UtcNow:dd/MM/yyyy}}","valor":"{{value}}"}]""")
                    });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static async Task<ISettings> Settings(decimal? cdi = null, decimal? ipca = null)
    {
        var store = new MemorySettingsStore();
        if (cdi is { } c) store.Set("finance.cdiFallbackPct", c);
        if (ipca is { } i) store.Set("finance.ipcaFallbackPct", i);
        var settings = new PlatformSettings(store, _ => null, new ManualClock(), NullLogger<PlatformSettings>.Instance);
        await settings.RefreshAsync(default);
        return settings;
    }

    private static async Task<(double, double)> Rates(ISettings? settings, params (int, string)[] known)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new CentralBank(known);
        return await new TreasuryPriceService(source, cache, new DadosDeMercadoService(source, cache), settings: settings)
            .GetReferenceRatesAsync(default);
    }

    [Fact]
    public async Task WithTheSourceDownTheReserveOfThePlatformIsUsed()
    {
        Assert.Equal((12.15, 4.5), await Rates(null));
        Assert.Equal((12.15, 4.5), await Rates(await Settings()));
        Assert.Equal((11.25, 4.1), await Rates(await Settings(11.25m, 4.1m)));
    }

    [Fact]
    public async Task ARateThatWasReadIsNeverReplacedByTheReserve()
    {
        var settings = await Settings(11.25m, 4.1m);
        Assert.Equal((14.9, 4.1), await Rates(settings, (4389, "14.90")));
        Assert.Equal((11.25, 5.2), await Rates(settings, (13522, "5.20")));
    }

    /// Without the series the balance is withheld. The return of the class is still published, on the reserve.
    [Fact]
    public async Task ABookWithoutASummaryIsReadWithTheReserve()
    {
        var curve = new YieldCurveConfig("pct_cdi", 100, "CDI");
        PortfolioTransaction row = new("t", "u", "2025-01-02", "Renda Fixa", "Aporte", "CDB-X", "Renda Fixa", 1, 1000, 1000, 0,
            "Liquidado", "", YieldCurve: curve);
        async Task<double?> Return(ISettings? settings)
        {
            var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
            repo.Transactions.Add(row);
            // A legacy book has its positions calculated on the read.
            repo.CoverageOverride = new(0, null, 1, 0, 0, true, "legacy") { ReadToken = "fake" };
            var read = await new GetPortfolioUseCase(repo, clock: new ManualClock(), settings: settings).ExecuteAsync("u", default);
            var asset = Assert.Single(read.Assets);
            Assert.Equal("missing_rate", asset.Pricing?.Reason);
            Assert.Equal(0, asset.BalanceBrl);
            return Assert.Single(read.ConsolidatedSummary!.ClassSummaries!).ProfitabilityPct;
        }
        double Expected(double cdi) => Math.Round(FixedIncomeYieldEngine.ComputeDetailedAccrual(
            [row], curve, new DateOnly(2026, 12, 31), cdi, FixedIncomeYieldEngine.DefaultIpcaAnnualPct).TwrProfitabilityPct, 2);
        Assert.Equal(Expected(12.15), await Return(null));
        Assert.Equal(Expected(12.15), await Return(await Settings()));
        Assert.Equal(Expected(8), await Return(await Settings(cdi: 8)));
        Assert.NotEqual(Expected(8), Expected(12.15));
    }
}
