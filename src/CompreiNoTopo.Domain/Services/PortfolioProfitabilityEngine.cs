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
    double? WithholdingNative = null, double FeesNative = 0)
{
    /// Identifiers this same payment had before. What was saved by hand may still point to one of them.
    [System.Text.Json.Serialization.JsonIgnore]
    public TextSet? Aliases { get; init; }
}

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
public static partial class PortfolioProfitabilityEngine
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
            ? CorporateDividendCanonicalizer.WithoutSettled(
                CorporateDividendCanonicalizer.Canonicalize(corporateDividends, assetClass, ticker))
            : corporateDividends;

        // 1) Replay exact historical quantity at each date and sum dividends received on `exDate`
        var (totalDividendsBrl, divPerShareBrlByMonth, firstTxDate, firstBuyPriceNative) =
            ReplayDividendsAndEntry(
                orderedAssetTxs,
                canonicalDividends,
                monthlyUsdBrl,
                effectiveFx,
                isUsd,
                asOfDate,
                // Amounts are the ones paid on the day. Closes restated by quantity events need them in the same unit.
                CloseBasis.Resolve(monthlyClosesNative, (corporateSplits ?? []).Select(e => (e.ExDate, e.Factor)), !isUsd) == CloseBasis.Adjusted
                    ? corporateSplits : null);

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
}
