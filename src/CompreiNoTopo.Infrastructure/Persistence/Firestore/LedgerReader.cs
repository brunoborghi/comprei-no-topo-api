using System.Globalization;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed class LedgerReader(IPortfolioReader portfolios, ITransactionPageReader pages) : ILedgerReader, ITransactionPageReader
{
    public Task<PortfolioSnapshot> ReadPortfolioAsync(string ownerId, CancellationToken ct) =>
        portfolios.ReadCompleteAsync(ownerId, ct);

    public Task<LedgerPage?> ReadPageAsync(string ownerId, DateOnly today, LedgerFilter filter, string? cursor,
        CancellationToken ct) => pages.ReadPageAsync(ownerId, today, filter, cursor, ct);
}

public sealed class MarketEvidenceReader(ISharedMarketRepository market, ITreasuryPriceProvider treasury,
    PortfolioReleases? releases = null) : IMarketEvidenceReader
{
    public async Task<ConsolidationMarketContext> ReadMarketAsync(PortfolioSnapshot data, CancellationToken ct, DateOnly? since = null)
    {
        var tickers = data.Transactions.Where(t => !string.IsNullOrWhiteSpace(t.Ticker) &&
            PortfolioConstants.NormalizeAssetClass(t.AssetClass) is not ("Renda Fixa" or "Tesouro" or "Previdência / Outros"))
            .Select(t => t.Ticker!.Trim().ToUpperInvariant()).Distinct();
        var events = new System.Collections.Concurrent.ConcurrentDictionary<string, List<HistoricalDividendEvent>>();
        var missing = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var doubts = new System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<IncomeDoubt>>(StringComparer.OrdinalIgnoreCase);
        var gaps = new System.Collections.Concurrent.ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(tickers, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (ticker, token) =>
            {
                gaps[ticker] = IncomeSources.Unavailable;
                if (ticker.Contains('/')) { missing[ticker] = true; return; }
                CorporateEventsCacheDocument? cached;
                try { cached = await market.ReadDividendBaseAsync(ticker, token); }
                catch (DividendReconciliationException) { missing[ticker] = true; return; }
                gaps[ticker] = cached is null ? IncomeSources.Unavailable : IncomeSources.Gap(ticker, cached.Events, cached.Sources, cached.ChosenSource != null);
                // A document with no event may hold only the state of a collection that failed.
                if (cached is null or { Events.Count: 0 })
                {
                    missing[ticker] = true;
                    var partial = new List<HistoricalDividendEvent>();
                    if ((releases ?? PortfolioReleases.Empty).Supplement(ticker, partial))
                    {
                        events[ticker] = partial;
                        gaps[ticker] ??= PortfolioReleases.Unconfirmed;
                    }
                    return;
                }
                var list = new List<HistoricalDividendEvent>();
                foreach (var ev in cached.Events)
                {
                    var kind = ev.Kind.ToLowerInvariant();
                    if (kind is not ("dividend" or "jcp")) continue;
                    DateOnly? payment = DateOnly.TryParseExact(ev.PaymentDate, "yyyy-MM-dd", out var date) ? date : null;
                    if (ev.AmountPerShare is not > 0 || payment == null && !string.IsNullOrEmpty(ev.PaymentDate))
                    { missing[ticker] = true; gaps[ticker] = "invalid_event"; continue; }
                    var ex = DateOnly.ParseExact(ev.ExDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (ex < since) continue;
                    list.Add(new(ex,
                        ev.AmountPerShare.Value, ev.Currency, kind == "jcp", payment, ev.Source, ev.Label,
                        ev.PublicEventId ?? ev.Id, ev.Installment, ev.Revision, ev.Announcement, ev.RecordDate)
                    { Aliases = ev.Aliases });
                }
                // An event dropped above is a gap of the source, in a month nobody knows.
                if ((releases ?? PortfolioReleases.Empty).Supplement(ticker, list, missing.ContainsKey(ticker) ? null : doubts))
                {
                    missing[ticker] = true;
                    if (!doubts.ContainsKey(ticker)) gaps[ticker] ??= PortfolioReleases.Unconfirmed;
                }
                events[ticker] = CorporateDividendCanonicalizer.Canonicalize(list, ticker: ticker);
            });
        var usd = events.Values.SelectMany(v => v).Any(v => v.Currency == "USD");
        var fx = usd ? await treasury.GetHistoricalMonthlyPtaxUsdBrlAsync(ct) : null;
        return PlanQuoteBook.Attach(data, data.Transactions, (releases ?? PortfolioReleases.Empty).PaymentSources(data.Transactions,
            new(CorporateDividendsByTicker: events, MonthlyUsdBrl: fx, IncomeOverrides: data.CorporateEventOverrides,
                DailyPtaxSales: usd ? await treasury.GetDailyPtaxSalesAsync(ct) : null, IncomeUnavailable: missing.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), IncomeDoubts: doubts, IncomeGaps: gaps)))!;
    }
}
