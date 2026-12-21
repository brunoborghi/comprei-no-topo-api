using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record HistoricalDividendEvent(
    DateOnly ExDate,
    double AmountPerShare,
    string Currency,
    bool IsJcp = false);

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
        IReadOnlyDictionary<string, double>? monthlyUsdBrl = null)
    {
        var variationPct = ComputeVariationPct(currentBalanceBrl, currentInvestedBrl);
        if (orderedAssetTxs.Count == 0)
        {
            return new AssetProfitabilityMetrics(variationPct, variationPct, 0.0, "modified_dietz");
        }

        var effectiveFx = isUsd && fxRate > 1.0 ? fxRate : 1.0;

        // 1) Replay exact historical quantity at each date and sum dividends received on `exDate`
        var (totalDividendsBrl, divPerShareBrlByMonth, firstTxDate, firstBuyPriceNative) =
            ReplayDividendsAndEntry(
                orderedAssetTxs,
                corporateDividends,
                monthlyUsdBrl,
                effectiveFx,
                isUsd,
                asOfDate);

        // 2) Monthly Total Return TWR (Método da Cota com proventos reinvestidos + câmbio BRL)
        if (firstTxDate.HasValue &&
            monthlyClosesNative is { Count: >= 2 } &&
            currentPriceNative is > 0)
        {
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
                monthlyUsdBrl);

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

    public static List<MonthlyProfitabilityPoint> BuildMonthlyProfitability(
        IReadOnlyList<MonthlyWealthPoint> monthlyHistory,
        DateOnly firstDate,
        DateOnly endDate,
        double totalProfitabilityPct,
        IReadOnlyDictionary<DateOnly, double>? historicalDailyCdiPct,
        double fallbackCdiAnnualPct = FixedIncomeYieldEngine.DefaultCdiAnnualPct)
    {
        if (monthlyHistory.Count == 0) return [];

        var cdiByMonth = FixedIncomeYieldEngine.ComputeCumulativeCdiPctByMonth(
            firstDate,
            endDate,
            historicalDailyCdiPct,
            fallbackCdiAnnualPct);

        var points = new List<MonthlyProfitabilityPoint>(monthlyHistory.Count);
        var lastIdx = monthlyHistory.Count - 1;
        var finalCdi = cdiByMonth.GetValueOrDefault(monthlyHistory[lastIdx].Month, 0.0);

        for (var i = 0; i < monthlyHistory.Count; i++)
        {
            var pt = monthlyHistory[i];
            var cdiPct = cdiByMonth.GetValueOrDefault(pt.Month, 0.0);
            double portTwr;
            if (i == lastIdx)
            {
                portTwr = Math.Round(totalProfitabilityPct, 2);
            }
            else if (finalCdi > 0.01)
            {
                var timeFraction = Math.Clamp(cdiPct / finalCdi, 0.0, 1.0);
                portTwr = Math.Round(totalProfitabilityPct * timeFraction, 2);
            }
            else
            {
                var progress = lastIdx > 0 ? (double)i / lastIdx : 1.0;
                portTwr = Math.Round(totalProfitabilityPct * progress, 2);
            }

            points.Add(new MonthlyProfitabilityPoint(
                Month: pt.Month,
                Label: pt.Label,
                PortfolioTwrPct: portTwr,
                CdiTwrPct: Math.Round(cdiPct, 2)));
        }

        return points;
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
                var valBrl = Math.Abs(tx.TotalBrl) * fx;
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

                var qtyOnExDate = ComputeQuantityUpToDate(orderedAssetTxs, ev.ExDate);
                if (qtyOnExDate <= 1e-8) continue;

                var netPerShare = ev.IsJcp ? ev.AmountPerShare * 0.85 : ev.AmountPerShare;
                var evFx = isUsd || string.Equals(ev.Currency, "USD", StringComparison.OrdinalIgnoreCase)
                    ? (ResolveMonthlyPrice(monthlyUsdBrl, ev.ExDate) ?? currentFxRate)
                    : 1.0;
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
        IReadOnlyDictionary<string, double>? monthlyUsdBrl)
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
                        quota *= (closeBrl + divBrl) / entryPriceBrl;
                        hasStepped = true;
                    }
                    prevPriceBrl = closeBrl;
                }
                else if (prevPriceBrl is > 0 && qtyInMonth > 1e-8)
                {
                    var divBrl = divPerShareBrlByMonth.GetValueOrDefault(ym, 0.0);
                    quota *= (closeBrl + divBrl) / prevPriceBrl.Value;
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

    private static double ComputeQuantityUpToDate(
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
