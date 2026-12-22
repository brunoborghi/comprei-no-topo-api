using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class DividendMarketProbe(
    B3OfficialMarketDataService b3Service,
    MarketProxyService marketProxy,
    CvmFiiDividendsService cvmService,
    DadosDeMercadoService dumpService) : IDividendMarketProbe
{
    public Task<DividendSourceProbeResult> ProbeB3Async(string ticker, CancellationToken ct)
    {
        if (!MarketProxyService.IsBrazilianExchangeTicker(ticker))
        {
            return Task.FromResult(B3OfficialMarketDataService.BuildProbe(
                "b3",
                "not_applicable",
                DateTimeOffset.UtcNow,
                [],
                "Ticker fora da B3.",
                applicable: false));
        }

        return b3Service.ProbeOfficialDividendsAsync(ticker, ct);
    }

    public Task<DividendSourceProbeResult> ProbeYahooAsync(string ticker, CancellationToken ct) =>
        marketProxy.ProbeYahooDividendsAsync(ticker, ct);

    public Task<DividendSourceProbeResult> ProbeBrapiAsync(string ticker, CancellationToken ct) =>
        marketProxy.ProbeBrapiDividendsAsync(ticker, ct);

    public Task<DividendSourceProbeResult> ProbeCvmAsync(string ticker, CancellationToken ct) =>
        cvmService.ProbeListedFiiDividendsAsync(ticker, ct);

    public DividendSourceProbeResult ProbeDump(string ticker)
    {
        var dumpEvents = dumpService.GetCorporateEventsForTicker(ticker);
        return B3OfficialMarketDataService.BuildProbe(
            "dump",
            dumpEvents.Count == 0 ? "empty" : "ok",
            DateTimeOffset.UtcNow,
            dumpEvents,
            dumpEvents.Count == 0 ? "Dump overlay sem eventos." : null,
            note: "Overlay de dump; não é fonte vencedora do cache.");
    }
}
