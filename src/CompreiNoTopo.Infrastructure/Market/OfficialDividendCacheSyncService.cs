using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class OfficialDividendCacheSyncService(
    ISharedMarketRepository sharedRepo,
    B3OfficialMarketDataService b3Service,
    MarketProxyService marketProxy) : IOfficialDividendCacheSyncService
{
    public async Task<bool> HasAdminChoiceAsync(string ticker, CancellationToken ct)
    {
        var document = await sharedRepo.GetCorporateEventsCacheDocumentAsync(ticker, ct);
        return !string.IsNullOrWhiteSpace(document?.ChosenSource);
    }

    public async Task<bool> SyncTickerAsync(string ticker, CancellationToken ct)
    {
        var document = sharedRepo.IsConfigured
            ? await sharedRepo.ReadDividendBaseAsync(ticker, ct)
            : null;
        var existing = document?.Events.ToList() ?? [];
        var adminChoice = !string.IsNullOrWhiteSpace(document?.ChosenSource);
        var b3Events = MarketProxyService.IsBrazilianExchangeTicker(ticker)
            ? await b3Service.FetchOfficialDividendsAsync(ticker, ct, TimeSpan.FromSeconds(12))
            : [];

        var b3HasPaymentDate = b3Events.Count > 0 && !MarketProxyService.CashEventsLackPaymentDate(b3Events);
        var canApplyB3 = b3Events.Count > 0 && (!adminChoice || b3HasPaymentDate);
        if (canApplyB3 && sharedRepo.IsConfigured)
        {
            var merged = MarketProxyService.MergeOfficialDividendHistory(ticker, existing, b3Events);
            if (merged.Count > 250) return false;
            if (existing.SequenceEqual(merged)) return true;
            await sharedRepo.PublishOfficialEventsAsync(ticker,merged,document?.Revision,
                adminChoice ? new CorporateEventsCacheWriteMeta(null,null,null) : null,ct);
            marketProxy.InvalidateCorporateEventsMemoryCache(ticker);
            return true;
        }

        if (adminChoice)
        {
            return false;
        }

        if (existing.Count == 0 || MarketProxyService.CashEventsLackPaymentDate(existing))
        {
            var warmed = await marketProxy.GetCorporateEventsAsync(
                ticker,
                "10y",
                ct,
                bypassCache: true,
                includeOfficialDividends: false, publish:false);
            var merged = MarketProxyService.MergeOfficialDividendHistory(ticker, existing, warmed);
            if (merged.Count > 250 || warmed.Count == 0) return false;
            if (sharedRepo.IsConfigured && merged.Count > 0)
            {
                await sharedRepo.PublishOfficialEventsAsync(ticker,merged,document?.Revision,null,ct);
                marketProxy.InvalidateCorporateEventsMemoryCache(ticker);
            }

            return merged.Count > 0;
        }

        return !MarketProxyService.IsBrazilianExchangeTicker(ticker);
    }
}
