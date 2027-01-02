using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class OfficialDividendCacheSyncService(
    ISharedMarketRepository sharedRepo,
    B3OfficialMarketDataService b3Service,
    MarketProxyService marketProxy,
    ILogger<OfficialDividendCacheSyncService>? logger = null) : IOfficialDividendCacheSyncService
{
    /// The stored history keeps the events of every source since the oldest one, close to 300 for an old
    /// company. The cap only stops a runaway merge from reaching the size limit of the document.
    public const int HistoryCap = 1000;

    public async Task<bool> HasAdminChoiceAsync(string ticker, CancellationToken ct)
    {
        var document = await sharedRepo.GetCorporateEventsCacheDocumentAsync(ticker, ct);
        return !string.IsNullOrWhiteSpace(document?.ChosenSource);
    }

    public async Task<bool> SyncTickerAsync(string ticker, CancellationToken ct, JobPublication? publication = null,
        Action<string>? onB3Refusal = null)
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
                var covered = Covered(probe.Status);
                logger?.LogWarning("Suplemento de proventos da B3 pendente. {Status} {Covered}", probe.Status, covered);
                return covered;
            }

            var b3Events = probe.Events;
            if (adminChoice && MarketProxyService.CashEventsLackPaymentDate(b3Events)) return RefuseB3("missing_payment_date");
            var merged = MarketProxyService.MergeOfficialDividendHistory(ticker, existing, b3Events,
                // The official answer takes the whole window of a history chosen by hand.
                brapiFirst: !adminChoice && marketProxy.Sources.BrapiFirst(MarketData.Dividends));
            if (merged.Count > HistoryCap) return RefuseB3("history_cap");
            if (existing.SequenceEqual(merged)) return true;
            await sharedRepo.PublishOfficialEventsAsync(ticker, merged, document?.Revision,
                adminChoice ? new CorporateEventsCacheWriteMeta(null, null, null) : null, ct, publication);
            marketProxy.InvalidateCorporateEventsMemoryCache(ticker);
            return true;

            // Pending is a ticker no source answered about. The reason is told either way.
            // One brapi does not have, or has no income of, is told by its step, and does not wait for an answer that cannot come.
            bool Covered(string reason)
            {
                onB3Refusal?.Invoke(reason);
                return marketProxy.BrapiAnsweredToday(ticker) || marketProxy.BrapiLacks(ticker);
            }

            bool RefuseB3(string reason)
            {
                Refuse(reason);
                return Covered(reason);
            }
        }

        if (adminChoice)
        {
            return Refuse("admin_choice");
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
            if (warmed.Count == 0) return Refuse("empty_collection");
            if (merged.Count > HistoryCap) return Refuse("history_cap");
            if (merged.Count > 0)
            {
                await sharedRepo.PublishOfficialEventsAsync(ticker, merged, document?.Revision, null, ct, publication);
                marketProxy.InvalidateCorporateEventsMemoryCache(ticker);
            }

            return merged.Count > 0;
        }

        return true;
    }

    // Nothing is stored. The reason goes to the log without the ticker.
    private bool Refuse(string reason)
    {
        logger?.LogWarning("Publicação de proventos recusada. {Reason}", reason);
        return false;
    }
}
