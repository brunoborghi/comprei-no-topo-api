using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public sealed record HistoricalDividendEvent(
    DateOnly ExDate,
    double AmountPerShare,
    string Currency,
    bool IsJcp = false,
    DateOnly? PaymentDate = null,
    string Source = "market",
    string Label = "", string? EventId = null, string Installment = "1", int Revision = 1,
    DateOnly? Announcement = null, DateOnly? RecordDate = null,
    double? WithholdingNative = null, double FeesNative = 0);

public sealed record HistoricalSplitEvent(
    DateOnly ExDate,
    double Factor);

public sealed record AssetProfitabilityMetrics(
    double VariationPct,
    double ProfitabilityPct,
    double TotalDividendsBrl,
    string ProfitabilityMethod);

/// <summary>
/// Server-side BFF engine separating simple Variation (return on remaining cost basis)
/// from cumulative Profitability (Time-Weighted Return with reinvested dividends & FX).
/// </summary>
public static class PortfolioProfitabilityEngine
{
    public static double ComputeVariationPct(double balanceBrl, double investedBrl) =>
        investedBrl > 0.0001
            ? Math.Round(((balanceBrl - investedBrl) / investedBrl) * 100.0, 2)
            : 0.0;

    public static AssetProfitabilityMetrics ComputeTreasuryProfitability(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        double currentPu,
        double currentBalanceBrl,
        double currentInvestedBrl,
        IReadOnlyDictionary<string, double>? monthlyPuHistory,
        DateOnly asOfDate)
    {
        var variationPct = ComputeVariationPct(currentBalanceBrl, currentInvestedBrl);
        if (orderedAssetTxs.Count == 0 || currentPu <= 0)
        {
            return new AssetProfitabilityMetrics(variationPct, variationPct, 0.0, "twr_treasury");
        }

        var quota = 1.0;
        var qty = 0.0;
        double? prevPrice = null;

        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                continue;

            var txQty = Math.Abs(tx.Quantity ?? 0);
            var txPrice = tx.UnitPrice is > 0
                ? tx.UnitPrice.Value
                : ResolveMonthlyPrice(monthlyPuHistory, txDate) ?? prevPrice ?? currentPu;

            if (qty > 1e-8 && prevPrice is > 0 && txPrice > 0)
            {
                quota *= txPrice / prevPrice.Value;
            }

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                qty += txQty;
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                qty = Math.Max(0, qty - txQty);
            }

            prevPrice = txPrice;
        }

        if (qty > 1e-8 && prevPrice is > 0 && currentPu > 0)
        {
            quota *= currentPu / prevPrice.Value;
        }

        var twrPct = Math.Round((quota - 1.0) * 100.0, 2);
        return new AssetProfitabilityMetrics(variationPct, twrPct, 0.0, "twr_treasury");
    }

    /// <summary>
    /// Computes Total Return TWR (Time-Weighted Return with reinvested dividends & BRL FX)
    /// for listed assets (Ações BR, FIIs, Stocks EUA, BDRs, ETFs, Cripto).
    /// Uses monthly closes + corporate dividend events on exDate (`data-com`) when available,
    /// falling back gracefully to Modified Dietz + replayed dividends.
    /// </summary>
    public static AssetProfitabilityMetrics ComputeListedAssetProfitability(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        double currentBalanceBrl,
        double currentInvestedBrl,
        double fxRate,
        bool isUsd,
        DateOnly asOfDate,
        double? currentPriceNative = null,
        IReadOnlyList<HistoricalDividendEvent>? corporateDividends = null,
        IReadOnlyDictionary<string, double>? monthlyClosesNative = null,
        IReadOnlyDictionary<string, double>? monthlyUsdBrl = null,
        IReadOnlyList<HistoricalSplitEvent>? corporateSplits = null,
        string? assetClass = null,
        string? ticker = null)
    {
        var variationPct = ComputeVariationPct(currentBalanceBrl, currentInvestedBrl);
        if (orderedAssetTxs.Count == 0)
        {
            return new AssetProfitabilityMetrics(variationPct, variationPct, 0.0, "modified_dietz");
        }

        var effectiveFx = isUsd && fxRate > 1.0 ? fxRate : 1.0;
        var canonicalDividends = corporateDividends is { Count: > 0 }
            ? CorporateDividendCanonicalizer.Canonicalize(corporateDividends, assetClass, ticker)
            : corporateDividends;

        // 1) Replay exact historical quantity at each date and sum dividends received on `exDate`
        var (totalDividendsBrl, divPerShareBrlByMonth, firstTxDate, firstBuyPriceNative) =
            ReplayDividendsAndEntry(
                orderedAssetTxs,
                canonicalDividends,
                monthlyUsdBrl,
                effectiveFx,
                isUsd,
                asOfDate);

        // 2) Monthly Total Return TWR (Método da Cota com proventos reinvestidos + câmbio BRL + ajuste de splits)
        if (firstTxDate.HasValue &&
            monthlyClosesNative is { Count: >= 2 } &&
            currentPriceNative is > 0)
        {
            var splitFactorByMonth = BuildSplitFactorByMonth(orderedAssetTxs, corporateSplits);
            var twrPct = ComputeMonthlyListedTwrPct(
                orderedAssetTxs,
                firstTxDate.Value,
                asOfDate,
                firstBuyPriceNative,
                currentPriceNative.Value,
                effectiveFx,
                isUsd,
                divPerShareBrlByMonth,
                monthlyClosesNative,
                monthlyUsdBrl,
                splitFactorByMonth);

            if (twrPct.HasValue)
            {
                return new AssetProfitabilityMetrics(
                    VariationPct: variationPct,
                    ProfitabilityPct: twrPct.Value,
                    TotalDividendsBrl: Math.Round(totalDividendsBrl, 2),
                    ProfitabilityMethod: "twr_monthly");
            }
        }

        // 3) Fallback: Modified Dietz Total Return including replayed corporate dividends
        var totalBuysBrl = 0.0;
        var totalSalesBrl = 0.0;
        var flows = new List<(DateOnly Date, double NetFlowBrl)>();
        DateOnly? firstFlowDate = null;

        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                continue;

            var qty = Math.Abs(tx.Quantity ?? 0);
            var rawTotal = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);
            var amountBrl = rawTotal;
            if (isUsd && tx.UnitPrice is > 0 && qty > 0)
            {
                var expectedNative = qty * tx.UnitPrice.Value;
                if (expectedNative > 0 && Math.Abs(Math.Abs(tx.TotalBrl) - expectedNative) / expectedNative < 0.05)
                {
                    var txFx = ResolveMonthlyPrice(monthlyUsdBrl, txDate) ?? effectiveFx;
                    amountBrl = (expectedNative + Math.Abs(tx.FeesBrl)) * txFx;
                }
            }

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                firstFlowDate ??= txDate;
                totalBuysBrl += amountBrl;
                flows.Add((txDate, amountBrl));
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                firstFlowDate ??= txDate;
                totalSalesBrl += amountBrl;
                flows.Add((txDate, -amountBrl));
            }
        }

        if (!firstFlowDate.HasValue || totalBuysBrl <= 0.01)
        {
            return new AssetProfitabilityMetrics(
                variationPct,
                variationPct,
                Math.Round(totalDividendsBrl, 2),
                "modified_dietz");
        }

        var totalDays = Math.Max(1, asOfDate.DayNumber - firstFlowDate.Value.DayNumber);
        var weightedCapital = 0.0;
        foreach (var (date, netFlow) in flows)
        {
            var daysHeld = Math.Max(0, asOfDate.DayNumber - date.DayNumber);
            var weight = (double)daysHeld / totalDays;
            weightedCapital += netFlow * weight;
        }

        var avgCapital = Math.Max(weightedCapital, currentInvestedBrl);
        if (avgCapital <= 0.01) avgCapital = totalBuysBrl;

        var totalGainBrl = (currentBalanceBrl + totalSalesBrl + totalDividendsBrl) - totalBuysBrl;
        var dietzPct = avgCapital > 0.01 ? (totalGainBrl / avgCapital) * 100.0 : variationPct;

        return new AssetProfitabilityMetrics(
            VariationPct: variationPct,
            ProfitabilityPct: Math.Round(dietzPct, 2),
            TotalDividendsBrl: Math.Round(totalDividendsBrl, 2),
            ProfitabilityMethod: "modified_dietz");
    }

    public static List<AssetClassPerformanceSummary> BuildClassSummaries(
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        IReadOnlyDictionary<string, double>? classTwrOverrides = null)
    {
        var totalPortfolioBalance = consolidatedAssets.Sum(a => Math.Max(0, a.BalanceBrl));
        var summaries = new List<AssetClassPerformanceSummary>();

        foreach (var group in consolidatedAssets.GroupBy(a => a.AssetClass, StringComparer.OrdinalIgnoreCase))
        {
            var list = group.ToList();
            var classBalance = Math.Round(list.Sum(a => a.BalanceBrl), 2);
            var classInvested = Math.Round(list.Sum(a => a.InvestedBrl), 2);
            var weightPct = totalPortfolioBalance > 0
                ? Math.Round((classBalance / totalPortfolioBalance) * 100.0, 2)
                : 0.0;
            var variationPct = ComputeVariationPct(classBalance, classInvested);

            double classProfitability;
            if (classTwrOverrides is not null && classTwrOverrides.TryGetValue(group.Key, out var overrideTwr))
            {
                classProfitability = Math.Round(overrideTwr, 2);
            }
            else
            {
                var weightSum = list.Sum(a => Math.Max(a.BalanceBrl, a.InvestedBrl));
                classProfitability = weightSum > 0
                    ? Math.Round(
                        list.Sum(a => Math.Max(a.BalanceBrl, a.InvestedBrl) * (a.ProfitabilityPct ?? a.VariationPct ?? variationPct)) / weightSum,
                        2)
                    : variationPct;
            }

            summaries.Add(new AssetClassPerformanceSummary(
                AssetClass: group.Key,
                AssetCount: list.Count,
                BalanceBrl: classBalance,
                InvestedBrl: classInvested,
                WeightPct: weightPct,
                VariationPct: variationPct,
                ProfitabilityPct: classProfitability));
        }

        return summaries.OrderByDescending(s => s.BalanceBrl).ToList();
    }

    /// <summary>
    /// Computes class-level TWR for Fixed Income across all transactions in the class so
    /// newly opened products (e.g. Turbo 120% CDI) enter as inflows without diluting
    /// prior years of the class's historical TWR quota.
    /// </summary>
    public static double? ComputeFixedIncomeClassTwrPct(
        IReadOnlyList<PortfolioAsset> fixedIncomeAssets,
        IEnumerable<PortfolioTransaction> allTransactions,
        DateOnly asOfDate,
        ConsolidationMarketContext? marketContext)
    {
        if (fixedIncomeAssets.Count == 0) return null;
        var fiTickers = fixedIncomeAssets
            .Select(a => a.Ticker)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var fiTxs = allTransactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) && fiTickers.Contains(t.Ticker.Trim()))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ToList();
        if (fiTxs.Count == 0) return null;

        // Weighted average CDI % across the class's active positions
        var totalBal = fixedIncomeAssets.Sum(a => Math.Max(0, a.BalanceBrl));
        var weightedRate = totalBal > 0
            ? fixedIncomeAssets.Sum(a => Math.Max(0, a.BalanceBrl) * (a.YieldCurve?.RateValue ?? 100.0)) / totalBal
            : 100.0;

        var classCurve = new YieldCurveConfig("pct_cdi", weightedRate, "CDI");
        var accrual = FixedIncomeYieldEngine.ComputeDetailedAccrual(
            fiTxs,
            classCurve,
            asOfDate,
            marketContext?.CdiAnnualPct ?? FixedIncomeYieldEngine.DefaultCdiAnnualPct,
            marketContext?.IpcaAnnualPct ?? FixedIncomeYieldEngine.DefaultIpcaAnnualPct,
            marketContext?.HistoricalDailyCdiPct,
            marketContext?.HistoricalMonthlyIpcaPct);

        return accrual.TwrProfitabilityPct;
    }

    /// <summary>
    /// Computes true class-level monthly TWR (Método da Cota da Classe) across ALL historical
    /// transactions in a listed asset class (including closed/sold positions), using monthly closes,
    /// BCB PTAX FX for USD assets, and reinvested net dividends on exDate.
    /// </summary>
    public static double? ComputeListedClassTwrPct(
        string assetClass,
        IReadOnlyList<PortfolioTransaction> allTransactions,
        IReadOnlyList<PortfolioAsset> currentClassAssets,
        DateOnly asOfDate,
        ConsolidationMarketContext? marketContext)
    {
        if (marketContext?.MonthlyClosesByTicker is null or { Count: 0 }) return null;

        var classTxs = allTransactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) &&
                        PortfolioConstants.NormalizeAssetClass(t.AssetClass)
                            .Equals(assetClass, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ToList();

        if (classTxs.Count == 0) return null;

        DateOnly? firstDate = null;
        var txsByTicker = new Dictionary<string, List<PortfolioTransaction>>(StringComparer.OrdinalIgnoreCase);
        var isUsdByTicker = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var tx in classTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            firstDate ??= d;
            var ticker = tx.Ticker!.Trim().ToUpperInvariant();
            if (!txsByTicker.TryGetValue(ticker, out var list))
            {
                list = [];
                txsByTicker[ticker] = list;
            }
            list.Add(tx);
            if (!isUsdByTicker.ContainsKey(ticker))
            {
                var normCur = PortfolioConstants.NormalizeCurrency(tx.Currency, assetClass);
                isUsdByTicker[ticker] = normCur.Equals("USD", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (!firstDate.HasValue || txsByTicker.Count == 0) return null;

        var activeByTicker = currentClassAssets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var defaultUsdBrl = marketContext?.UsdBrlRate is > 1.0 ? marketContext.UsdBrlRate : 5.72;
        var monthlyUsdBrl = marketContext?.MonthlyUsdBrl;

        // Precompute monthly net cash flows (BRL) and monthly net dividends (BRL) across all tickers in the class
        var netFlowByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var divByMonth = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var (ticker, tList) in txsByTicker)
        {
            var isUsd = activeByTicker.TryGetValue(ticker, out var activeAsset)
                ? activeAsset.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase)
                : isUsdByTicker.GetValueOrDefault(ticker, false);
            var tickerFx = activeAsset is { FxRate: > 1.0 } ? activeAsset.FxRate : defaultUsdBrl;

            foreach (var tx in tList)
            {
                if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                    continue;
                var ym = $"{txDate.Year:D4}-{txDate.Month:D2}";
                var qty = Math.Abs(tx.Quantity ?? 0);
                var amountBrl = ResolveTransactionAmountBrl(tx, qty, isUsd, txDate, monthlyUsdBrl, tickerFx);

                if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                    tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
                {
                    netFlowByMonth[ym] = netFlowByMonth.GetValueOrDefault(ym) + amountBrl;
                }
                else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                         tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
                {
                    netFlowByMonth[ym] = netFlowByMonth.GetValueOrDefault(ym) - amountBrl;
                }
            }

            List<HistoricalDividendEvent>? corpDivs = null;
            marketContext?.CorporateDividendsByTicker?.TryGetValue(ticker, out corpDivs);
            var matchedCorp = false;
            if (corpDivs is { Count: > 0 })
            {
                var effectiveCorpDivs = CorporateDividendCanonicalizer.Canonicalize(corpDivs, assetClass, ticker);
                foreach (var ev in effectiveCorpDivs)
                {
                    if (ev.ExDate > asOfDate || ev.AmountPerShare <= 0) continue;
                    var q = ComputeQuantityUpToDate(tList, ev.RecordDate ?? ev.ExDate);
                    if (q <= 1e-8) continue;
                    var isUsdEv = isUsd || ev.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
                    var netPerShare = ev.AmountPerShare * NetDividendMultiplier(ev.IsJcp, isUsdEv, ev.ExDate);
                    var evFx = 1.0;
                    if (isUsdEv && (monthlyUsdBrl == null || !monthlyUsdBrl.TryGetValue(ev.ExDate.ToString("yyyy-MM",CultureInfo.InvariantCulture),out evFx) || evFx <= 0)) continue;
                    var ym = $"{ev.ExDate.Year:D4}-{ev.ExDate.Month:D2}";
                    divByMonth[ym] = divByMonth.GetValueOrDefault(ym) + (q * netPerShare * evFx);
                    matchedCorp = true;
                }
            }

            if (!matchedCorp)
            {
                foreach (var tx in tList)
                {
                    if (!tx.Type.Equals("Dividendo", StringComparison.OrdinalIgnoreCase) &&
                        !tx.Type.Equals("Rendimento", StringComparison.OrdinalIgnoreCase) &&
                        !tx.Type.Equals("JCP", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                        continue;
                    var fx = isUsd && tx.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase)
                        ? (ResolveMonthlyPrice(monthlyUsdBrl, txDate) ?? tickerFx)
                        : 1.0;
                    var ym = $"{txDate.Year:D4}-{txDate.Month:D2}";
                    divByMonth[ym] = divByMonth.GetValueOrDefault(ym) + Math.Abs(tx.TotalBrl);
                }
            }
        }

        var cursor = new DateOnly(firstDate.Value.Year, firstDate.Value.Month, 1);
        var endMonth = new DateOnly(asOfDate.Year, asOfDate.Month, 1);
        var quota = 1.0;
        var prevMvBrl = 0.0;
        var hasStepped = false;

        while (cursor <= endMonth)
        {
            var ym = $"{cursor.Year:D4}-{cursor.Month:D2}";
            var isLastMonth = cursor == endMonth;
            var monthEndDay = isLastMonth
                ? asOfDate
                : new DateOnly(cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month));

            var mvBrl = 0.0;
            foreach (var (ticker, tList) in txsByTicker)
            {
                if (isLastMonth)
                {
                    if (activeByTicker.TryGetValue(ticker, out var active))
                    {
                        mvBrl += Math.Max(0, active.BalanceBrl);
                    }
                    continue;
                }

                var qty = ComputeQuantityUpToDate(tList, monthEndDay);
                if (qty <= 1e-8) continue;

                var isUsd = activeByTicker.TryGetValue(ticker, out var act)
                    ? act.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase)
                    : isUsdByTicker.GetValueOrDefault(ticker, false);
                var tickerFx = act is { FxRate: > 1.0 } ? act.FxRate : defaultUsdBrl;
                var fx = isUsd ? (ResolveMonthlyPrice(monthlyUsdBrl, monthEndDay) ?? tickerFx) : 1.0;

                IReadOnlyDictionary<string, double>? closes = null;
                marketContext?.MonthlyClosesByTicker?.TryGetValue(ticker, out closes);
                var priceNative = ResolveMonthlyPrice(closes, monthEndDay)
                    ?? ResolveLastTransactionUnitPrice(tList, monthEndDay)
                    ?? (act is { CurrentPrice: > 0 } ? act.CurrentPrice : 0.0);

                if (priceNative > 0)
                {
                    mvBrl += qty * priceNative * fx;
                }
            }

            var cfBrl = netFlowByMonth.GetValueOrDefault(ym, 0.0);
            var divBrl = divByMonth.GetValueOrDefault(ym, 0.0);

            if (prevMvBrl > 1.0)
            {
                var denom = prevMvBrl + (0.5 * cfBrl);
                if (denom <= 1.0) denom = Math.Max(prevMvBrl, Math.Abs(cfBrl));
                if (denom > 1.0)
                {
                    var r = (mvBrl + divBrl - prevMvBrl - cfBrl) / denom;
                    r = Math.Clamp(r, -0.55, 0.85);
                    quota *= 1.0 + r;
                    hasStepped = true;
                }
            }
            else if (cfBrl > 1.0 && mvBrl > 0)
            {
                var r = (mvBrl + divBrl - cfBrl) / cfBrl;
                r = Math.Clamp(r, -0.55, 0.85);
                quota *= 1.0 + r;
                hasStepped = true;
            }

            prevMvBrl = mvBrl;
            cursor = cursor.AddMonths(1);
        }

        return hasStepped ? Math.Round((quota - 1.0) * 100.0, 2) : null;
    }

    /// <summary>
    /// Builds a single pre-computed, BFF-authoritative dividends summary across ALL historical
    /// transactions (active and closed positions), net of 15% JCP withholding and converted to BRL
    /// using historical BCB PTAX FX for USD assets. Persisted in Firestore consolidated/summary for O(1) reads.
    /// </summary>
    public static DividendsConsolidatedSummary BuildDividendsConsolidatedSummary(
        IReadOnlyList<PortfolioTransaction> allTransactions,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        DateOnly asOfDate,
        ConsolidationMarketContext? marketContext, int limit = 500)
    {
        var activeByTicker = consolidatedAssets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var entries = new List<ConsolidatedDividendEntry>();
        var rights = new List<IncomeRight>();
        var complete = marketContext is {IncomeUnavailable:false, CorporateDividendsByTicker:not null};
        static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var group in allTransactions.Where(t=>!string.IsNullOrWhiteSpace(t.Ticker))
                     .GroupBy(t=>t.Ticker!.Trim().ToUpperInvariant()))
        {
            var ticker = group.Key;
            var txs = group.OrderBy(t=>t.Date,StringComparer.Ordinal).ToList();
            var assetClass = activeByTicker.GetValueOrDefault(ticker)?.AssetClass ?? PortfolioConstants.NormalizeAssetClass(txs[0].AssetClass);
            var manual = new List<(PortfolioTransaction Tx,ConsolidatedDividendEntry Entry)>();
            foreach (var tx in txs.Where(t => t.Type is "Dividendo" or "Rendimento" or "JCP").DistinctBy(t=>t.Id))
            {
                if (!DateOnly.TryParseExact(tx.Date,"yyyy-MM-dd",out var date) || tx.TotalBrl < 0 ||
                    tx.Status is "Cancelado" or "Cancelada") { complete=false; continue; }
                var row = new ConsolidatedDividendEntry(tx.Id,tx.Date,tx.Date,ticker,assetClass,tx.Type,
                    tx.Quantity ?? 0,tx.UnitPrice ?? 0,tx.Currency,tx.Currency=="BRL"?1:0,Math.Round(tx.TotalBrl,2),
                    "manual",string.IsNullOrWhiteSpace(tx.Notes)?tx.Type:tx.Notes,
                    date>asOfDate || tx.Status=="A Receber"?"A Receber":"Pago");
                manual.Add((tx,row));
                entries.Add(row);
            }
            if (marketContext?.CorporateDividendsByTicker?.TryGetValue(ticker,out var events)!=true)
            {
                if (assetClass is "Ações BR" or "FIIs" or "Stocks EUA" or "BDRs" or "ETFs") complete=false;
                continue;
            }
            var used = new HashSet<string>();
            var ordered = txs.Where(t=>t.Status is not ("Cancelado" or "Cancelada" or "A Receber")).ToList();
            foreach (var ev in CorporateDividendCanonicalizer.Canonicalize(events!,assetClass,ticker))
            {
                var record = ev.RecordDate ?? ev.ExDate;
                if (ev.RecordDate == null) complete=false;
                if (record > asOfDate || ev.AmountPerShare <= 0) continue;
                var qty = ComputeQuantityUpToDate(ordered,record);
                if (qty <= 1e-8) continue;
                var kind = ev.IsJcp ? "JCP" : assetClass=="FIIs" ? "Rendimento" : "Dividendo";
                var id = string.IsNullOrWhiteSpace(ev.EventId)
                    ? FormattableString.Invariant($"{ticker}|{kind}|{ev.ExDate:yyyyMMdd}|{ev.PaymentDate:yyyyMMdd}|{ev.AmountPerShare:R}|{ev.Currency}")
                    : ev.EventId;
                var key = $"{id}#{ev.Installment}";
                var overrides = (marketContext.IncomeOverrides ?? []).Where(o=>o.OwnerId==txs[0].OwnerId &&
                    o.Ticker.Equals(ticker,StringComparison.OrdinalIgnoreCase) && (o.EventKey==key ||
                    ev.Installment=="1" && o.EventKey==id)).ToArray();
                var ov = overrides.Length==1 ? overrides[0] : null;
                var pay = ev.PaymentDate;
                if (ev.Source.Equals("cvm",StringComparison.OrdinalIgnoreCase)) pay=null;
                if (DateOnly.TryParseExact(ov?.PaymentDate,"yyyy-MM-dd",out var overrideDay)) pay=overrideDay;
                var unit = ov?.AmountPerShare ?? ev.AmountPerShare;
                var gross = Math.Round(qty*unit, 8);
                var usd = ev.Currency.Equals("USD",StringComparison.OrdinalIgnoreCase);
                var rate = ov?.TaxRatePct/100 ?? (1-NetDividendMultiplier(ev.IsJcp,usd,ev.ExDate));
                var tax = ev.WithholdingNative ?? Math.Round(gross*rate,8);
                var net = Math.Round(gross-tax-ev.FeesNative,8);
                var month = pay?.ToString("yyyy-MM",CultureInfo.InvariantCulture);
                double? fx = ev.Currency=="BRL" ? 1 : null;
                if (usd && month!=null && marketContext.MonthlyUsdBrl?.TryGetValue(month,out var quote)==true && quote>0)
                    fx=quote;
                double? total = ov?.TotalOverrideBrl ?? (fx.HasValue ? Math.Round(net*fx.Value,2) : null);
                var links = manual.Where(m=>m.Tx.Type==kind && (m.Tx.ExternalId==key ||
                    ev.Installment=="1" && m.Tx.ExternalId==id)).ToArray();
                if (links.Length==0 && pay.HasValue && total.HasValue)
                    links=manual.Where(m=>m.Tx.Type==kind && string.IsNullOrWhiteSpace(m.Tx.ExternalId) &&
                        m.Tx.Date==Iso(pay.Value) && m.Entry.NetTotalBrl==total.Value).ToArray();
                var status = ov?.Action is "ignore" or "delete" ? "ignored" :
                    overrides.Length>1 || links.Length>1 || net<0 || tax<0 || ev.FeesNative<0 || total<0 ? "review" :
                    links.Length==1 ? used.Add(links[0].Tx.Id) ? "linked":"review" :
                    pay==null ? "missing_payment" : total==null ? "missing_fx" : pay>asOfDate ? "upcoming":"paid";
                if (status=="linked")
                {
                    if (links[0].Tx.Date != (pay is {} pd ? Iso(pd) : null) || total != links[0].Entry.NetTotalBrl) complete=false;
                    var linked=links[0];
                    total=linked.Entry.NetTotalBrl;
                    entries[entries.IndexOf(linked.Entry)] = linked.Entry with { ExDate=Iso(ev.ExDate),Quantity=qty,UnitAmountNative=unit };
                }
                if (status is "review" or "missing_payment" or "missing_fx") complete=false;
                rights.Add(new(id,ev.Installment,ev.Revision,ticker,kind,ev.Source,
                    ev.Announcement is {} announced?Iso(announced):null,Iso(record),Iso(ev.ExDate),
                    pay is {} payment?Iso(payment):null,qty,unit,gross,tax,ev.FeesNative,net,ev.Currency,
                    fx,usd && fx!=null?marketContext.FxSource:null,usd && fx!=null?month:null,total,status,
                    status=="linked"?links[0].Tx.Id:null,ov?.Id,ev.WithholdingNative==null && ov?.TaxRatePct==null));
                if (status is not ("paid" or "upcoming")) continue;
                entries.Add(new(key,Iso(pay!.Value),Iso(ev.ExDate),ticker,assetClass,kind,qty,unit,ev.Currency,fx??0,
                    total!.Value,ev.Source,string.IsNullOrWhiteSpace(ev.Label)?kind:ev.Label,status=="paid"?"Pago":"A Receber"));
            }
        }
        var cutoff12m = asOfDate.AddMonths(-12);
        var cutoffPrev12m = asOfDate.AddMonths(-24);
        var totalAllTime = 0.0;
        var total12m = 0.0;
        var totalPrev12m = 0.0;
        var upcomingTotal = 0.0;

        var monthlyAgg = new Dictionary<string, (double Total, Dictionary<string, double> ByClass)>(StringComparer.Ordinal);
        var tickerAgg = new Dictionary<string, (string AssetClass, double AllTime, double Last12m, int Count)>(StringComparer.OrdinalIgnoreCase);

        foreach (var e in entries)
        {
            var isUpcoming = e.Status.Equals("A Receber", StringComparison.OrdinalIgnoreCase);
            if (isUpcoming)
            {
                upcomingTotal += e.NetTotalBrl;
            }

            var ym = e.Date.Length >= 7 ? e.Date[..7] : e.ExDate[..7];
            var is12m = DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                        d > cutoff12m && d <= asOfDate;
            var isPrev12m = d > cutoffPrev12m && d <= cutoff12m;

            if (!isUpcoming)
            {
                totalAllTime += e.NetTotalBrl;
                if (!monthlyAgg.TryGetValue(ym, out var mAcc))
                {
                    mAcc = (0.0, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));
                }
                mAcc.Total += e.NetTotalBrl;
                mAcc.ByClass[e.AssetClass] = Math.Round(mAcc.ByClass.GetValueOrDefault(e.AssetClass) + e.NetTotalBrl, 2);
                monthlyAgg[ym] = mAcc;

                if (is12m) total12m += e.NetTotalBrl;
                else if (isPrev12m) totalPrev12m += e.NetTotalBrl;
            }

            if (!tickerAgg.TryGetValue(e.Ticker, out var tAcc))
            {
                tAcc = (e.AssetClass, 0.0, 0.0, 0);
            }
            var paidAmount = isUpcoming ? 0.0 : e.NetTotalBrl;
            tickerAgg[e.Ticker] = (tAcc.AssetClass, tAcc.AllTime + paidAmount, tAcc.Last12m + (is12m && !isUpcoming ? e.NetTotalBrl : 0.0), tAcc.Count + 1);
        }

        var yoyGrowthPct = totalPrev12m > 0.01
            ? Math.Round(((total12m - totalPrev12m) / totalPrev12m) * 100.0, 2)
            : 0.0;
        var monthlyAvg12m = Math.Round(total12m / 12.0, 2);
        var monthlySeries = monthlyAgg
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new ConsolidatedMonthlyDividend(
                Month: kv.Key,
                TotalBrl: Math.Round(kv.Value.Total, 2),
                ByClass: kv.Value.ByClass))
            .ToList();

        var byTicker = tickerAgg
            .OrderByDescending(kv => kv.Value.AllTime)
            .Select(kv => new ConsolidatedDividendsByTicker(
                Ticker: kv.Key,
                AssetClass: kv.Value.AssetClass,
                TotalAllTimeBrl: Math.Round(kv.Value.AllTime, 2),
                Total12mBrl: Math.Round(kv.Value.Last12m, 2),
                SharePct: totalAllTime > 0.01 ? Math.Round((kv.Value.AllTime / totalAllTime) * 100.0, 2) : 0.0,
                EventsCount: kv.Value.Count))
            .ToList();

        var orderedEntries = entries
            .OrderByDescending(e => e.Date, StringComparer.Ordinal)
            .ThenBy(e => e.Ticker, StringComparer.Ordinal)
            .Take(limit)
            .ToList();

        return new DividendsConsolidatedSummary(
            TotalAllTimeBrl: Math.Round(totalAllTime, 2),
            Total12mBrl: Math.Round(total12m, 2),
            MonthlyAverage12mBrl: monthlyAvg12m,
            YoyGrowthPct: yoyGrowthPct,
            ProjectedAnnualBrl: Math.Round(upcomingTotal, 2),
            MonthlySeries: monthlySeries,
            ByTicker: byTicker,
            Entries: orderedEntries,
            UpcomingTotalBrl: Math.Round(upcomingTotal, 2),
            IncomeBook: new("income.v1",Iso(cutoff12m),Iso(asOfDate),complete && entries.Count<=limit && rights.Count<=limit,"announced",rights.OrderByDescending(r=>r.RecordDate).Take(limit).ToList()));
    }

    /// <summary>
    /// Statutory net dividend multiplier:
    /// - US Stocks/REITs: 30% withholding tax (0.70)
    /// - BR JCP: 15% IR up to 2025 (0.85), 17.5% IR from 2026 onwards (0.825)
    /// - BR Dividends & FII Rendimentos: tax-exempt (1.0)
    /// </summary>
    internal static double NetDividendMultiplier(bool isJcp, bool isUsd, DateOnly exDate)
    {
        if (isUsd) return 0.70;
        if (isJcp) return exDate.Year >= 2026 ? 0.825 : 0.85;
        return 1.0;
    }

    private static double ResolveTransactionAmountBrl(
        PortfolioTransaction tx,
        double qty,
        bool isUsd,
        DateOnly txDate,
        IReadOnlyDictionary<string, double>? monthlyUsdBrl,
        double fallbackFx)
    {
        var rawTotal = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);
        if (!isUsd) return rawTotal;
        if (tx.UnitPrice is > 0 && qty > 0)
        {
            var expectedNative = qty * tx.UnitPrice.Value;
            if (expectedNative > 0 && Math.Abs(Math.Abs(tx.TotalBrl) - expectedNative) / expectedNative < 0.05)
            {
                var txFx = ResolveMonthlyPrice(monthlyUsdBrl, txDate) ?? fallbackFx;
                return (expectedNative + Math.Abs(tx.FeesBrl)) * txFx;
            }
        }
        return rawTotal;
    }

    private static double? ResolveLastTransactionUnitPrice(
        IReadOnlyList<PortfolioTransaction> orderedTxs,
        DateOnly cutoffDate)
    {
        double? last = null;
        foreach (var tx in orderedTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            if (d > cutoffDate) break;
            if (tx.UnitPrice is > 0) last = tx.UnitPrice.Value;
        }
        return last;
    }

    private static Dictionary<string, double> BuildSplitFactorByMonth(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        IReadOnlyList<HistoricalSplitEvent>? corporateSplits)
    {
        var map = new Dictionary<string, double>(StringComparer.Ordinal);
        if (corporateSplits is { Count: > 0 })
        {
            foreach (var sp in corporateSplits)
            {
                if (sp.Factor <= 0 || Math.Abs(sp.Factor - 1.0) < 0.005) continue;
                var ym = $"{sp.ExDate.Year:D4}-{sp.ExDate.Month:D2}";
                map[ym] = map.GetValueOrDefault(ym, 1.0) * sp.Factor;
            }
        }

        // Also respect user-recorded Desdobramento / Grupamento when no corporate split exists for that month
        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                continue;
            var ym = $"{d.Year:D4}-{d.Month:D2}";
            if (map.ContainsKey(ym)) continue;

            if (tx.Type.Equals("Desdobramento", StringComparison.OrdinalIgnoreCase) && tx.EventFactor is > 1.01)
            {
                map[ym] = tx.EventFactor.Value;
            }
            else if (tx.Type.Equals("Grupamento", StringComparison.OrdinalIgnoreCase) && tx.EventFactor is > 0)
            {
                map[ym] = tx.EventFactor.Value < 1.0 ? tx.EventFactor.Value : 1.0 / tx.EventFactor.Value;
            }
        }

        return map;
    }

    public static double ComputePortfolioProfitabilityPct(
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        double fallbackVariationPct)
    {
        var weightSum = consolidatedAssets.Sum(a => Math.Max(a.BalanceBrl, a.InvestedBrl));
        if (weightSum <= 0.01) return fallbackVariationPct;

        var weighted = consolidatedAssets.Sum(a =>
            Math.Max(a.BalanceBrl, a.InvestedBrl) * (a.ProfitabilityPct ?? a.VariationPct ?? fallbackVariationPct)) / weightSum;
        return Math.Round(weighted, 2);
    }

    private static (
        double TotalDividendsBrl,
        Dictionary<string, double> DivPerShareBrlByMonth,
        DateOnly? FirstTxDate,
        double? FirstBuyPriceNative) ReplayDividendsAndEntry(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        IReadOnlyList<HistoricalDividendEvent>? corporateDividends,
        IReadOnlyDictionary<string, double>? monthlyUsdBrl,
        double currentFxRate,
        bool isUsd,
        DateOnly asOfDate)
    {
        DateOnly? firstTxDate = null;
        double? firstBuyPriceNative = null;
        var manualDivsByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var manualDivTotalBrl = 0.0;

        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                continue;

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                if (!firstTxDate.HasValue)
                {
                    firstTxDate = txDate;
                    firstBuyPriceNative = tx.UnitPrice is > 0 ? tx.UnitPrice.Value : null;
                }
            }
            else if (tx.Type.Equals("Dividendo", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Rendimento", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("JCP", StringComparison.OrdinalIgnoreCase))
            {
                var fx = isUsd && string.Equals(tx.Currency, "USD", StringComparison.OrdinalIgnoreCase)
                    ? (ResolveMonthlyPrice(monthlyUsdBrl, txDate) ?? currentFxRate)
                    : 1.0;
                var valBrl = Math.Abs(tx.TotalBrl);
                manualDivTotalBrl += valBrl;
                var ym = $"{txDate.Year:D4}-{txDate.Month:D2}";
                manualDivsByMonth[ym] = manualDivsByMonth.GetValueOrDefault(ym) + valBrl;
            }
        }

        var divPerShareBrlByMonth = new Dictionary<string, double>(StringComparer.Ordinal);
        var totalDividendsBrl = 0.0;

        if (corporateDividends is { Count: > 0 } && firstTxDate.HasValue)
        {
            foreach (var ev in corporateDividends.OrderBy(e => e.ExDate))
            {
                if (ev.ExDate < firstTxDate.Value || ev.ExDate > asOfDate || ev.AmountPerShare <= 0)
                    continue;

                var qtyOnExDate = ComputeQuantityUpToDate(orderedAssetTxs, ev.RecordDate ?? ev.ExDate);
                if (qtyOnExDate <= 1e-8) continue;

                var isUsdEv = isUsd || string.Equals(ev.Currency, "USD", StringComparison.OrdinalIgnoreCase);
                var netPerShare = ev.AmountPerShare * NetDividendMultiplier(ev.IsJcp, isUsdEv, ev.ExDate);
                var evFx = 1.0;
                if (isUsdEv && (monthlyUsdBrl == null || !monthlyUsdBrl.TryGetValue(ev.ExDate.ToString("yyyy-MM",CultureInfo.InvariantCulture),out evFx) || evFx <= 0)) continue;
                var perShareBrl = netPerShare * evFx;
                totalDividendsBrl += qtyOnExDate * perShareBrl;

                var ym = $"{ev.ExDate.Year:D4}-{ev.ExDate.Month:D2}";
                divPerShareBrlByMonth[ym] = divPerShareBrlByMonth.GetValueOrDefault(ym) + perShareBrl;
            }
        }

        // If no corporate events matched, use manual dividend transactions
        if (totalDividendsBrl <= 0.0001 && manualDivTotalBrl > 0)
        {
            totalDividendsBrl = manualDivTotalBrl;
            foreach (var (ym, divBrl) in manualDivsByMonth)
            {
                if (DateOnly.TryParseExact($"{ym}-28", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    var q = ComputeQuantityUpToDate(orderedAssetTxs, d);
                    if (q > 1e-8)
                    {
                        divPerShareBrlByMonth[ym] = divPerShareBrlByMonth.GetValueOrDefault(ym) + (divBrl / q);
                    }
                }
            }
        }

        return (totalDividendsBrl, divPerShareBrlByMonth, firstTxDate, firstBuyPriceNative);
    }

    private static double? ComputeMonthlyListedTwrPct(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        DateOnly firstTxDate,
        DateOnly asOfDate,
        double? firstBuyPriceNative,
        double currentPriceNative,
        double currentFxRate,
        bool isUsd,
        IReadOnlyDictionary<string, double> divPerShareBrlByMonth,
        IReadOnlyDictionary<string, double> monthlyClosesNative,
        IReadOnlyDictionary<string, double>? monthlyUsdBrl,
        IReadOnlyDictionary<string, double>? splitFactorByMonth = null)
    {
        var cursor = new DateOnly(firstTxDate.Year, firstTxDate.Month, 1);
        var endMonth = new DateOnly(asOfDate.Year, asOfDate.Month, 1);
        var quota = 1.0;
        double? prevPriceBrl = null;
        var hasStepped = false;

        while (cursor <= endMonth)
        {
            var ym = $"{cursor.Year:D4}-{cursor.Month:D2}";
            var isLastMonth = cursor == endMonth;
            var monthEndDay = isLastMonth
                ? asOfDate
                : new DateOnly(cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month));

            var qtyInMonth = ComputeQuantityUpToDate(orderedAssetTxs, monthEndDay);
            var closeNative = isLastMonth
                ? currentPriceNative
                : ResolveMonthlyPrice(monthlyClosesNative, monthEndDay);
            var fx = !isUsd
                ? 1.0
                : (isLastMonth ? currentFxRate : (ResolveMonthlyPrice(monthlyUsdBrl, monthEndDay) ?? currentFxRate));

            if (closeNative is > 0)
            {
                var closeBrl = closeNative.Value * fx;

                if (prevPriceBrl is null && qtyInMonth > 1e-8)
                {
                    // Entry month: measure return from actual first buy price (in BRL at entry FX) to month close
                    var entryPriceNative = firstBuyPriceNative is > 0 ? firstBuyPriceNative.Value : closeNative.Value;
                    var entryFx = !isUsd ? 1.0 : (ResolveMonthlyPrice(monthlyUsdBrl, firstTxDate) ?? fx);
                    var entryPriceBrl = entryPriceNative * entryFx;
                    var divBrl = divPerShareBrlByMonth.GetValueOrDefault(ym, 0.0);
                    if (entryPriceBrl > 0)
                    {
                        var effectiveCloseBrl = ApplyNominalSplitAdjustmentIfNeeded(closeBrl, entryPriceBrl, splitFactorByMonth, ym);
                        quota *= (effectiveCloseBrl + divBrl) / entryPriceBrl;
                        hasStepped = true;
                    }
                    prevPriceBrl = closeBrl;
                }
                else if (prevPriceBrl is > 0 && qtyInMonth > 1e-8)
                {
                    var divBrl = divPerShareBrlByMonth.GetValueOrDefault(ym, 0.0);
                    var effectiveCloseBrl = ApplyNominalSplitAdjustmentIfNeeded(closeBrl, prevPriceBrl.Value, splitFactorByMonth, ym);
                    quota *= (effectiveCloseBrl + divBrl) / prevPriceBrl.Value;
                    hasStepped = true;
                    prevPriceBrl = closeBrl;
                }
                else if (qtyInMonth <= 1e-8)
                {
                    // Position closed during this month: freeze quota until re-entry
                    prevPriceBrl = closeBrl;
                }
            }

            cursor = cursor.AddMonths(1);
        }

        if (!hasStepped) return null;
        return Math.Round((quota - 1.0) * 100.0, 2);
    }

    /// <summary>
    /// Self-detects nominal (unadjusted) COTAHIST closes vs split-adjusted Yahoo closes:
    /// only multiplies by splitFactor when the observed price jump matches the expected split drop/rise.
    /// </summary>
    private static double ApplyNominalSplitAdjustmentIfNeeded(
        double closeBrl,
        double prevPriceBrl,
        IReadOnlyDictionary<string, double>? splitFactorByMonth,
        string ym)
    {
        if (splitFactorByMonth is null || prevPriceBrl <= 0 || !splitFactorByMonth.TryGetValue(ym, out var factor))
            return closeBrl;

        var rawRatio = closeBrl / prevPriceBrl;
        if (factor > 1.05 && rawRatio < (1.0 / factor) * 1.45)
        {
            return closeBrl * factor;
        }
        if (factor > 0 && factor < 0.95 && rawRatio > (1.0 / factor) * 0.65)
        {
            return closeBrl * factor;
        }
        return closeBrl;
    }

    public static double ComputeQuantityUpToDate(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        DateOnly cutoffDate)
    {
        var qty = 0.0;
        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
                continue;
            if (txDate > cutoffDate) break;

            var q = Math.Abs(tx.Quantity ?? 0);
            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                qty += q;
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                qty = Math.Max(0, qty - q);
            }
            else if (tx.Type.Equals("Desdobramento", StringComparison.OrdinalIgnoreCase))
            {
                if (tx.EventFactor is > 0) qty *= tx.EventFactor.Value;
                else if (q > 0) qty += q;
            }
            else if (tx.Type.Equals("Grupamento", StringComparison.OrdinalIgnoreCase))
            {
                if (tx.EventFactor is > 0 and < 1) qty *= tx.EventFactor.Value;
                else if (tx.EventFactor is > 1) qty /= tx.EventFactor.Value;
                else if (q > 0) qty = Math.Max(0, qty - q);
            }
            else if (tx.Type.Equals("Bonificação", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Bonificacao", StringComparison.OrdinalIgnoreCase))
            {
                qty += q;
            }
        }
        return qty;
    }

    private static double? ResolveMonthlyPrice(
        IReadOnlyDictionary<string, double>? monthlyMap,
        DateOnly date)
    {
        if (monthlyMap is null || monthlyMap.Count == 0) return null;
        var ym = $"{date.Year:D4}-{date.Month:D2}";
        if (monthlyMap.TryGetValue(ym, out var exact) && exact > 0) return exact;

        // Look back up to 2 months for slight calendar gaps
        var prev1 = date.AddMonths(-1);
        var ym1 = $"{prev1.Year:D4}-{prev1.Month:D2}";
        if (monthlyMap.TryGetValue(ym1, out var p1) && p1 > 0) return p1;

        var prev2 = date.AddMonths(-2);
        var ym2 = $"{prev2.Year:D4}-{prev2.Month:D2}";
        if (monthlyMap.TryGetValue(ym2, out var p2) && p2 > 0) return p2;

        return null;
    }
}
