using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class OfficialDividendCacheSyncService(
    ISharedMarketRepository sharedRepo,
    B3OfficialMarketDataService b3Service,
    MarketProxyService marketProxy,
    ILogger<OfficialDividendCacheSyncService>? logger = null) : IOfficialDividendCacheSyncService
{
    public async Task<bool> HasAdminChoiceAsync(string ticker, CancellationToken ct)
    {
        var document = await sharedRepo.GetCorporateEventsCacheDocumentAsync(ticker, ct);
        return !string.IsNullOrWhiteSpace(document?.ChosenSource);
    }

    public async Task<bool> SyncTickerAsync(string ticker, CancellationToken ct, JobPublication? publication = null)
    {
        if (publication is { Completed: true }) return true;
        if (!sharedRepo.IsConfigured) return false;
        var document = await sharedRepo.ReadDividendBaseAsync(ticker, ct);
        var existing = document?.Events.ToList() ?? [];
        var adminChoice = !string.IsNullOrWhiteSpace(document?.ChosenSource);
        if (MarketProxyService.IsBrazilianExchangeTicker(ticker))
        {
            // Each official run needs fresh evidence. Interactive caches and alternative
            // providers cannot attest to the result of a B3 request.
            var probe = await b3Service.ProbeOfficialDividendsAsync(ticker, ct);
            if (probe.Status == "empty") return true;
            if (probe.Status != "ok")
            {
                logger?.LogWarning("Suplemento de proventos da B3 pendente. {Status}", probe.Status);
                return false;
            }

            var b3Events = probe.Events;
            if (adminChoice && MarketProxyService.CashEventsLackPaymentDate(b3Events)) return false;
            var merged = MarketProxyService.MergeOfficialDividendHistory(ticker, existing, b3Events);
            if (merged.Count > 250) return false;
            if (existing.SequenceEqual(merged)) return true;
            await sharedRepo.PublishOfficialEventsAsync(ticker, merged, document?.Revision,
                adminChoice ? new CorporateEventsCacheWriteMeta(null, null, null) : null, ct, publication);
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
                includeOfficialDividends: false, publish: false);
            var merged = MarketProxyService.MergeOfficialDividendHistory(ticker, existing, warmed);
            if (merged.Count > 250 || warmed.Count == 0) return false;
            if (merged.Count > 0)
            {
                await sharedRepo.PublishOfficialEventsAsync(ticker, merged, document?.Revision, null, ct, publication);
                marketProxy.InvalidateCorporateEventsMemoryCache(ticker);
            }

            return merged.Count > 0;
        }

        return true;
    }
}
