using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public static partial class PortfolioProfitabilityEngine
{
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

            // A class with no priced position has no balance to compare with its cost.
            // Zero would read as a total loss.
            var unpriced = list.All(a => a.Pricing is { Reason: not null, ValueBrl: null });
            summaries.Add(new AssetClassPerformanceSummary(
                AssetClass: group.Key,
                AssetCount: list.Count,
                BalanceBrl: classBalance,
                InvestedBrl: classInvested,
                WeightPct: weightPct,
                VariationPct: unpriced ? null : variationPct,
                ProfitabilityPct: unpriced && classTwrOverrides?.ContainsKey(group.Key) != true ? null : classProfitability));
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

        // One blended CDI rate only describes a class where every position follows the CDI by a percentage.
        if (fixedIncomeAssets.Any(a => a.YieldCurve is { CurveType: not "pct_cdi" }))
            return ComputeMixedCurveClassTwrPct(fixedIncomeAssets, fiTxs, asOfDate, marketContext);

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

    // Each position accrues on its own curve. The class quota is linked at every
    // day with a movement, so a deposit or redemption is never read as return.
    private static double? ComputeMixedCurveClassTwrPct(IReadOnlyList<PortfolioAsset> assets,
        List<PortfolioTransaction> rows, DateOnly asOfDate, ConsolidationMarketContext? context)
    {
        var books = assets.Select(a => (
            Curve: a.YieldCurve is { } own && AssetPricing.Valid(own) ? own : new YieldCurveConfig("pct_cdi", 100.0, "CDI"),
            Rows: rows.Where(t => string.Equals(t.Ticker?.Trim(), a.Ticker, StringComparison.OrdinalIgnoreCase)).ToList()))
            .Where(b => b.Rows.Count > 0).ToList();
        var days = new SortedSet<DateOnly>();
        foreach (var row in rows)
            if (DateOnly.TryParseExact(row.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                d <= asOfDate) days.Add(d);
        if (days.Count == 0) return null;

        double Value(DateOnly day, bool including) => books.Sum(b =>
        {
            var until = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var known = b.Rows.Where(t => string.CompareOrdinal(t.Date.Trim(), until) is var order &&
                (including ? order <= 0 : order < 0)).ToList();
            return known.Count == 0 ? 0 : FixedIncomeYieldEngine.ComputeDetailedAccrual(known, b.Curve, day,
                context?.CdiAnnualPct ?? FixedIncomeYieldEngine.DefaultCdiAnnualPct,
                context?.IpcaAnnualPct ?? FixedIncomeYieldEngine.DefaultIpcaAnnualPct,
                context?.HistoricalDailyCdiPct, context?.HistoricalMonthlyIpcaPct).GrossBalanceBrl;
        });

        var quota = 1.0;
        double opening = 0;
        foreach (var day in days)
        {
            if (opening > 0) quota *= Value(day, false) / opening;
            opening = Value(day, true);
        }
        if (opening > 0 && asOfDate > days.Max) quota *= Value(asOfDate, true) / opening;
        return double.IsFinite(quota) ? Math.Round((quota - 1.0) * 100.0, 2) : null;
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
                         tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase) ||
                         tx.Type == FixedIncomeYieldEngine.Amortization)
                {
                    netFlowByMonth[ym] = netFlowByMonth.GetValueOrDefault(ym) - amountBrl;
                }
            }

            List<HistoricalDividendEvent>? corpDivs = null;
            marketContext?.CorporateDividendsByTicker?.TryGetValue(ticker, out corpDivs);
            var matchedCorp = false;
            if (corpDivs is { Count: > 0 })
            {
                var effectiveCorpDivs = CorporateDividendCanonicalizer.WithoutSettled(
                    CorporateDividendCanonicalizer.Canonicalize(corpDivs, assetClass, ticker));
                foreach (var ev in effectiveCorpDivs)
                {
                    if (ev.ExDate > asOfDate || ev.AmountPerShare <= 0) continue;
                    var q = ComputeQuantityUpToDate(tList, ev.RecordDate ?? ev.ExDate);
                    if (q <= 1e-8) continue;
                    var isUsdEv = isUsd || ev.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);
                    var netPerShare = ev.AmountPerShare * NetDividendMultiplier(ev.IsJcp, isUsdEv, ev.ExDate);
                    var evFx = 1.0;
                    if (isUsdEv && (monthlyUsdBrl == null || !monthlyUsdBrl.TryGetValue(ev.ExDate.ToString("yyyy-MM", CultureInfo.InvariantCulture), out evFx) || evFx <= 0)) continue;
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
}
