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

    [Fact]
    public async Task ABookWithoutASummaryIsReadWithTheReserve()
    {
        async Task<double> Balance(ISettings? settings)
        {
            var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
            repo.Transactions.Add(new("t", "u", "2025-01-02", "Renda Fixa", "Aporte", "CDB-X", "Renda Fixa", 1, 1000, 1000, 0, "Liquidado", "",
                YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI")));
            // A legacy book has its positions calculated on the read.
            var book = new Legacy(repo);
            var read = await new GetPortfolioUseCase(book, clock: new ManualClock(), settings: settings).ExecuteAsync("u", default);
            return Assert.Single(read.Assets).BalanceBrl;
        }
        double Expected(double cdi) => FixedIncomeYieldEngine.ComputeAccruedBalance(
            [new("t", "u", "2025-01-02", "Renda Fixa", "Aporte", "CDB-X", "Renda Fixa", 1, 1000, 1000, 0, "Liquidado", "")],
            new YieldCurveConfig("pct_cdi", 100, "CDI"), new DateOnly(2026, 12, 31), cdi).AccruedBalanceBrl;
        Assert.Equal(Expected(12.15), await Balance(null));
        Assert.Equal(Expected(12.15), await Balance(await Settings()));
        Assert.Equal(Expected(8), await Balance(await Settings(cdi: 8)));
        Assert.NotEqual(Expected(8), Expected(12.15));
    }

    private sealed class Legacy(IPortfolioReader inner) : IPortfolioReader
    {
        public bool IsConfigured => true;
        public Task<PortfolioSnapshot> ReadRecalculationBasisAsync(string uid, string? deleteId, CancellationToken ct) => ReadCompleteAsync(uid, ct);
        public async Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct)
        {
            var read = await inner.ReadCompleteAsync(uid, ct);
            return read with { Coverage = read.Coverage! with { Status = "legacy" } };
        }
    }
}
