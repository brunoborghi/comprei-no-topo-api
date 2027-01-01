using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class ReconcilePortfolioUseCase(
    IPortfolioReader reader, IPortfolioProjection projection, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null,
    ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    private static readonly HashSet<string> NonListedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Renda Fixa",
        "Tesouro",
        "Previdência / Outros"
    };

    public async Task<ReconcilePortfolioResult> ExecuteAsync(string uid, CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        var snapshot = await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "reconcile", "reconcile", ct);
        var time = ConsolidationContextHelper.Capture(clock);
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, snapshot.Transactions, ct);

        if (liveQuoteProvider is not null)
        {
            var listedTickers = snapshot.Transactions
                .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) &&
                            !NonListedClasses.Contains(PortfolioConstants.NormalizeAssetClass(t.AssetClass)))
                .Select(t => t.Ticker!.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (listedTickers.Count > 0)
            {
                var incomplete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var doubts = new Dictionary<string, IReadOnlyList<IncomeDoubt>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using var enrichCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    enrichCts.CancelAfter(TimeSpan.FromSeconds(15));

                    var hasPtax = marketCtx.MonthlyUsdBrl is { Count: > 0 };
                    var held = snapshot.Assets.Where(a => a.Quantity > 0).Select(a => a.Ticker.Trim())
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var eventsTask = liveQuoteProvider.GetCorporateEventsCoverageAsync(listedTickers, enrichCts.Token, held);
                    var closesRequest = hasPtax
                        ? listedTickers
                        : listedTickers.Append("USDBRL=X").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var closesTask = liveQuoteProvider.GetMonthlyClosesBatchAsync(closesRequest, enrichCts.Token);
                    await Task.WhenAll(eventsTask, closesTask);

                    var divByTicker = new Dictionary<string, List<HistoricalDividendEvent>>(StringComparer.OrdinalIgnoreCase);
                    var splitsByTicker = new Dictionary<string, List<HistoricalSplitEvent>>(StringComparer.OrdinalIgnoreCase);
                    var gaps = (await eventsTask).IncomeGaps?.ToDictionary(StringComparer.OrdinalIgnoreCase);
                    void Uncertain(string ticker)
                    {
                        incomplete.Add(ticker);
                        if (gaps != null && !doubts.ContainsKey(ticker)) gaps[ticker] = gaps.GetValueOrDefault(ticker) ?? PortfolioReleases.Unconfirmed;
                    }
                    foreach (var (ticker, evList) in (await eventsTask).Events)
                    {
                        var divs = new List<HistoricalDividendEvent>();
                        var splits = new List<HistoricalSplitEvent>();
                        foreach (var ev in evList)
                        {
                            if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
                                continue;

                            var isDiv = ev.Kind.Equals("dividend", StringComparison.OrdinalIgnoreCase);
                            var isJcp = ev.Kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);
                            if ((isDiv || isJcp) && ev.AmountPerShare is > 0)
                            {
                                DateOnly? payDate = null;
                                if (!string.IsNullOrWhiteSpace(ev.PaymentDate) &&
                                    DateOnly.TryParseExact(ev.PaymentDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd))
                                {
                                    payDate = pd;
                                }
                                divs.Add(new HistoricalDividendEvent(
                                    exDate,
                                    ev.AmountPerShare.Value,
                                    ev.Currency,
                                    isJcp,
                                    payDate,
                                    ev.Source,
                                    ev.Label, ev.PublicEventId ?? ev.Id, ev.Installment, ev.Revision, ev.Announcement, ev.RecordDate)
                                { Aliases = ev.Aliases });
                            }
                            else if ((ev.Kind.Equals("split", StringComparison.OrdinalIgnoreCase) ||
                                      ev.Kind.Equals("bonus", StringComparison.OrdinalIgnoreCase)) &&
                                     ev.Numerator is > 0 && ev.Denominator is > 0)
                            {
                                var factor = ev.Numerator.Value / ev.Denominator.Value;
                                // The same event read twice would be applied twice.
                                if (factor > 0 && Math.Abs(factor - 1.0) > 0.005 &&
                                    !splits.Any(x => x.ExDate == exDate && Math.Abs(x.Factor - factor) < 1e-9))
                                {
                                    splits.Add(new HistoricalSplitEvent(exDate, factor));
                                }
                            }
                        }
                        if (_releases.Supplement(ticker, divs, doubts)) Uncertain(ticker);
                        if (evList.Count > 0 || divs.Count > 0)
                        {
                            divByTicker[ticker] = CorporateDividendCanonicalizer.Canonicalize(divs, ticker: ticker);
                        }
                        if (splits.Count > 0) splitsByTicker[ticker] = splits;
                    }

                    var collected = await eventsTask;
                    var completedEvents = collected.Events;
                    foreach (var ticker in listedTickers.Where(t => !completedEvents.ContainsKey(t)))
                    {
                        var partial = new List<HistoricalDividendEvent>();
                        if (!_releases.Supplement(ticker, partial)) continue;
                        divByTicker[ticker] = partial;
                        Uncertain(ticker);
                    }

                    IReadOnlyDictionary<string, double>? resolvedUsdBrl = hasPtax
                        ? marketCtx.MonthlyUsdBrl
                        : ((await closesTask).TryGetValue("USDBRL=X", out var yahooUsdBrl) ? yahooUsdBrl : null);
                    marketCtx = marketCtx with
                    {
                        CorporateDividendsByTicker = divByTicker,
                        IncomeUnavailable = incomplete,
                        IncomeDoubts = doubts,
                        IncomeGaps = gaps,
                        CorporateSplitsByTicker = splitsByTicker,
                        MonthlyClosesByTicker = (await closesTask),
                        SplitAdjustedCloses = true,
                        SplitCoverageFrom = collected.CoveredFrom,
                        SplitFeedFailed = collected.Failed,
                        MonthlyUsdBrl = resolvedUsdBrl,
                        IncomeOverrides = snapshot.CorporateEventOverrides,
                        FxSource = hasPtax ? "sgs1.monthly" : "yahoo.monthly"
                    };
                }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    marketCtx = marketCtx with { IncomeUnavailable = listedTickers.ToHashSet(StringComparer.OrdinalIgnoreCase) };
                }
            }
        }

        marketCtx = PlanQuoteBook.Attach(snapshot, snapshot.Transactions, _releases.Attach(snapshot.Transactions, marketCtx))!;
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions, existingByTicker, marketCtx);

        if (liveQuoteProvider is not null && consolidated.Count > 0)
        {
            consolidated = await EnrichWithLiveQuotesAsync(consolidated, snapshot.Transactions, marketCtx, liveQuoteProvider, time, ct);
        }

        var version = _releases.Versions.Dividends;
        if (version != null && snapshot.Transactions.Any(t => t.Ticker != null && _releases.Applies(t.Ticker) &&
            marketCtx.CorporateDividendsByTicker?.ContainsKey(t.Ticker) != true))
            throw new PortfolioConflictException("Base de proventos incompleta. Reconciliação não publicada.");
        var previous = ConsolidationContextHelper.EligiblePrefix(snapshot, _releases);
        var attached = marketCtx;
        attached = await TwrMarketRefresh.ExtendAtAsync(attached, snapshot.Transactions, liveQuoteProvider, ct, time.Instant);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time, snapshot.Transactions, consolidated, marketContext: attached, previous: previous)
            with
        { DividendRelease = version };

        var receipt = attempt?.Confirm("reconcile", checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await projection.PublishProjectionAsync(snapshot, consolidated, summary, receipt, ct);

        return new ReconcilePortfolioResult(
            ConsolidatedAssetsCount: consolidated.Count,
            MonthlyHistoryPoints: summary.MonthlyHistory.Count,
            TotalBalanceBrl: summary.TotalBalanceBrl,
            TotalInvestedBrl: summary.TotalInvestedBrl,
            ReconciledAt: summary.UpdatedAt,
            Receipt: receipt);
    }

    private static async Task<List<PortfolioAsset>> EnrichWithLiveQuotesAsync(
        List<PortfolioAsset> assets,
        IReadOnlyList<PortfolioTransaction> allTransactions,
        ConsolidationMarketContext marketCtx,
        ILiveQuoteProvider provider,
        ConsolidationTime time,
        CancellationToken ct)
    {
        var listedTickers = assets
            .Where(a => !NonListedClasses.Contains(a.AssetClass))
            .Select(a => a.Ticker.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (listedTickers.Count == 0) return assets;

        var quotes = new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var requestList = listedTickers.Append("USDBRL=X").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var chunk in requestList.Chunk(25))
            {
                var batch = await provider.GetQuotesAsync(chunk, ct);
                foreach (var kv in batch)
                {
                    if (kv.Value.Clock?.Operational == true) quotes[kv.Key] = kv.Value;
                }
            }
        }
        catch
        {
            return assets;
        }

        var usdBrl = quotes.TryGetValue("USDBRL=X", out var fxQuote) && fxQuote.Price > 0
            ? fxQuote.Price
            : 0;

        var txsByTicker = allTransactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .GroupBy(t => t.Ticker!.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var asOfDate = marketCtx.AsOfDate ?? DateOnly.FromDateTime(time.Instant.UtcDateTime);

        var enriched = new List<PortfolioAsset>(assets.Count);
        foreach (var asset in assets)
        {
            if (NonListedClasses.Contains(asset.AssetClass) ||
                !quotes.TryGetValue(asset.Ticker, out var q) ||
                q.Price <= 0)
            {
                enriched.Add(asset);
                continue;
            }

            var isCryptoInBrl = asset.AssetClass.Equals("Cripto", StringComparison.OrdinalIgnoreCase) &&
                                asset.Currency.Equals("BRL", StringComparison.OrdinalIgnoreCase) &&
                                q.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

            var unitPrice = isCryptoInBrl ? q.Price * usdBrl : q.Price;
            var isUsdAsset = asset.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
            var fxRate = isUsdAsset ? usdBrl : 1.0;
            var balanceNative = Math.Round(asset.Quantity * unitPrice, 2);
            var balanceBrl = Math.Round(balanceNative * fxRate, 2);
            var investedBrl = asset.InvestedBrl;
            if ((!isCryptoInBrl && !q.Currency.Equals(asset.Currency, StringComparison.OrdinalIgnoreCase)) ||
                ((isCryptoInBrl || isUsdAsset) && usdBrl <= 0))
            {
                enriched.Add(asset);
                continue;
            }
            var assetTxs = txsByTicker.GetValueOrDefault(asset.Ticker) ?? [];
            List<HistoricalDividendEvent>? corpDivs = null;
            marketCtx.CorporateDividendsByTicker?.TryGetValue(asset.Ticker, out corpDivs);
            IReadOnlyDictionary<string, double>? monthlyCloses = null;
            marketCtx.MonthlyClosesByTicker?.TryGetValue(asset.Ticker, out monthlyCloses);

            var prof = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(
                assetTxs,
                balanceBrl,
                investedBrl,
                fxRate,
                isUsdAsset,
                asOfDate,
                currentPriceNative: unitPrice,
                corporateDividends: corpDivs,
                monthlyClosesNative: monthlyCloses,
                monthlyUsdBrl: marketCtx.MonthlyUsdBrl,
                assetClass: asset.AssetClass,
                ticker: asset.Ticker);

            enriched.Add(asset with
            {
                CurrentPrice = Math.Round(unitPrice, 4),
                FxRate = fxRate,
                BalanceNative = balanceNative,
                BalanceBrl = balanceBrl,
                InvestedBrl = investedBrl,
                DailyChangePct = q.ChangePct.HasValue ? Math.Round(q.ChangePct.Value, 2) : null,
                Pricing = asset.Pricing! with
                {
                    Method = "market",
                    AsOf = q.UpdatedAt,
                    ValueBrl = balanceBrl,
                    Reason = asset.Pricing.CostBrl == null ? "missing_cost_fx" : null
                },
                VariationPct = asset.Pricing.CostBrl == null ? null : prof.VariationPct,
                ProfitabilityPct = asset.Pricing.CostBrl == null ? null : prof.ProfitabilityPct,
                TotalDividendsBrl = prof.TotalDividendsBrl,
                ProfitabilityMethod = asset.Pricing.CostBrl == null ? "unavailable" : prof.ProfitabilityMethod
            });
        }

        return enriched.OrderByDescending(a => a.BalanceBrl).ToList();
    }
}
