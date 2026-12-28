using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public static partial class PortfolioProfitabilityEngine
{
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
        DateOnly asOfDate,
        IReadOnlyList<HistoricalSplitEvent>? restatedBy = null)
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
                if (isUsdEv && (monthlyUsdBrl == null || !monthlyUsdBrl.TryGetValue(ev.ExDate.ToString("yyyy-MM", CultureInfo.InvariantCulture), out evFx) || evFx <= 0)) continue;
                var perShareBrl = netPerShare * evFx;
                totalDividendsBrl += qtyOnExDate * perShareBrl;

                var ym = $"{ev.ExDate.Year:D4}-{ev.ExDate.Month:D2}";
                var later = (restatedBy ?? []).Where(e => e.ExDate > ev.ExDate && e.Factor > 0).Aggregate(1d, (f, e) => f * e.Factor);
                divPerShareBrlByMonth[ym] = divPerShareBrlByMonth.GetValueOrDefault(ym) + perShareBrl / later;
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
