using System.Globalization;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record AssetProfitabilityMetrics(
    double VariationPct,
    double ProfitabilityPct,
    double TotalDividendsBrl,
    string ProfitabilityMethod);

/// <summary>
/// Server-side BFF engine separating simple Variation (return on remaining cost basis)
/// from cumulative Profitability (Time-Weighted Return / Total Return with dividends).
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

        // Sub-period TWR using historical monthly PU when available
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
                : ResolveMonthlyPu(monthlyPuHistory, txDate) ?? prevPrice ?? currentPu;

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

    public static AssetProfitabilityMetrics ComputeListedAssetProfitability(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        double currentBalanceBrl,
        double currentInvestedBrl,
        double fxRate,
        bool isUsd,
        DateOnly asOfDate)
    {
        var variationPct = ComputeVariationPct(currentBalanceBrl, currentInvestedBrl);
        if (orderedAssetTxs.Count == 0)
        {
            return new AssetProfitabilityMetrics(variationPct, variationPct, 0.0, "modified_dietz");
        }

        var effectiveFx = isUsd && fxRate > 1.0 ? fxRate : 1.0;
        var totalBuysBrl = 0.0;
        var totalSalesBrl = 0.0;
        var totalDividendsBrl = 0.0;
        var flows = new List<(DateOnly Date, double NetFlowBrl)>();
        DateOnly? firstDate = null;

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
                    amountBrl = (expectedNative + Math.Abs(tx.FeesBrl)) * effectiveFx;
                }
            }

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                firstDate ??= txDate;
                totalBuysBrl += amountBrl;
                flows.Add((txDate, amountBrl));
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                firstDate ??= txDate;
                totalSalesBrl += amountBrl;
                flows.Add((txDate, -amountBrl));
            }
            else if (tx.Type.Equals("Dividendo", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Rendimento", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("JCP", StringComparison.OrdinalIgnoreCase))
            {
                var divBrl = isUsd && string.Equals(tx.Currency, "USD", StringComparison.OrdinalIgnoreCase)
                    ? Math.Abs(tx.TotalBrl) * effectiveFx
                    : Math.Abs(tx.TotalBrl);
                totalDividendsBrl += divBrl;
            }
        }

        if (!firstDate.HasValue || totalBuysBrl <= 0.01)
        {
            return new AssetProfitabilityMetrics(
                variationPct,
                variationPct,
                Math.Round(totalDividendsBrl, 2),
                "modified_dietz");
        }

        var totalDays = Math.Max(1, asOfDate.DayNumber - firstDate.Value.DayNumber);
        var weightedCapital = 0.0;
        foreach (var (date, netFlow) in flows)
        {
            var daysHeld = Math.Max(0, asOfDate.DayNumber - date.DayNumber);
            var weight = (double)daysHeld / totalDays;
            weightedCapital += netFlow * weight;
        }

        var avgCapital = Math.Max(weightedCapital, currentInvestedBrl);
        if (avgCapital <= 0.01)
        {
            avgCapital = totalBuysBrl;
        }

        var totalGainBrl = (currentBalanceBrl + totalSalesBrl + totalDividendsBrl) - totalBuysBrl;
        var dietzPct = avgCapital > 0.01 ? (totalGainBrl / avgCapital) * 100.0 : variationPct;

        return new AssetProfitabilityMetrics(
            VariationPct: variationPct,
            ProfitabilityPct: Math.Round(dietzPct, 2),
            TotalDividendsBrl: Math.Round(totalDividendsBrl, 2),
            ProfitabilityMethod: "modified_dietz");
    }

    public static List<AssetClassPerformanceSummary> BuildClassSummaries(
        IReadOnlyList<PortfolioAsset> consolidatedAssets)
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

            // Capital/balance-weighted profitability across assets in the class
            var weightSum = list.Sum(a => Math.Max(a.BalanceBrl, a.InvestedBrl));
            var weightedProf = weightSum > 0
                ? list.Sum(a => Math.Max(a.BalanceBrl, a.InvestedBrl) * (a.ProfitabilityPct ?? a.VariationPct ?? variationPct)) / weightSum
                : variationPct;

            summaries.Add(new AssetClassPerformanceSummary(
                AssetClass: group.Key,
                AssetCount: list.Count,
                BalanceBrl: classBalance,
                InvestedBrl: classInvested,
                WeightPct: weightPct,
                VariationPct: variationPct,
                ProfitabilityPct: Math.Round(weightedProf, 2)));
        }

        return summaries.OrderByDescending(s => s.BalanceBrl).ToList();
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
                // Shape monthly cumulative TWR smoothly along the real CDI time curve anchored to totalProfitabilityPct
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

    private static double? ResolveMonthlyPu(
        IReadOnlyDictionary<string, double>? monthlyPuHistory,
        DateOnly date)
    {
        if (monthlyPuHistory is null || monthlyPuHistory.Count == 0) return null;
        var ym = $"{date.Year:D4}-{date.Month:D2}";
        return monthlyPuHistory.TryGetValue(ym, out var pu) && pu > 0 ? pu : null;
    }
}
