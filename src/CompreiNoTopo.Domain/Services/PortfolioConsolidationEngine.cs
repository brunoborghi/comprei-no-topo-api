using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public sealed record ConsolidationMarketContext(
    double CdiAnnualPct = FixedIncomeYieldEngine.DefaultCdiAnnualPct,
    double IpcaAnnualPct = FixedIncomeYieldEngine.DefaultIpcaAnnualPct,
    IReadOnlyDictionary<string, double>? TreasuryUnitPrices = null,
    DateOnly? AsOfDate = null,
    IReadOnlyDictionary<DateOnly, double>? HistoricalDailyCdiPct = null,
    IReadOnlyDictionary<(int Year, int Month), double>? HistoricalMonthlyIpcaPct = null,
    double UsdBrlRate = 5.72,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? HistoricalMonthlyTreasuryPu = null,
    IReadOnlyDictionary<string, List<HistoricalDividendEvent>>? CorporateDividendsByTicker = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? MonthlyClosesByTicker = null,
    IReadOnlyDictionary<string, double>? MonthlyUsdBrl = null,
    IReadOnlyDictionary<string, List<HistoricalSplitEvent>>? CorporateSplitsByTicker = null);

public static partial class PortfolioConsolidationEngine
{
    private static readonly string[] PtMonthAbbr =
    [
        "Jan", "Fev", "Mar", "Abr", "Mai", "Jun",
        "Jul", "Ago", "Set", "Out", "Nov", "Dez"
    ];

    [GeneratedRegex(@"[^a-zA-Z0-9_-]")]
    private static partial Regex InvalidDocIdChars();

    public static string SanitizeDocId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Guid.NewGuid().ToString("N")[..16];
        }

        var cleaned = InvalidDocIdChars().Replace(raw.Trim(), "_");
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    public static string BuildDeduplicationKey(PortfolioTransaction tx)
    {
        if (!string.IsNullOrWhiteSpace(tx.ExternalId))
        {
            return $"ext:{tx.ExternalId.Trim().ToLowerInvariant()}";
        }

        var ticker = (tx.Ticker ?? string.Empty).Trim().ToUpperInvariant();
        var qty = Math.Round(tx.Quantity ?? 0, 8).ToString("0.########", CultureInfo.InvariantCulture);
        var price = Math.Round(tx.UnitPrice ?? 0, 4).ToString("0.####", CultureInfo.InvariantCulture);
        var total = Math.Round(tx.TotalBrl, 2).ToString("0.00", CultureInfo.InvariantCulture);
        return $"{tx.Date.Trim()}|{tx.Type.Trim().ToUpperInvariant()}|{ticker}|{qty}|{price}|{total}";
    }

    public static (List<PortfolioTransaction> NewItems, int SkippedDuplicates) DeduplicateTransactions(
        IEnumerable<PortfolioTransaction> existing,
        IEnumerable<PortfolioTransaction> incoming)
    {
        var seenExternalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var existingCompositeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var tx in existing)
        {
            var key = BuildDeduplicationKey(tx);
            if (!string.IsNullOrWhiteSpace(tx.ExternalId))
            {
                seenExternalIds.Add(key);
            }
            else
            {
                existingCompositeCounts[key] = existingCompositeCounts.TryGetValue(key, out var count) ? count + 1 : 1;
            }
        }

        var newItems = new List<PortfolioTransaction>();
        var skipped = 0;

        foreach (var tx in incoming)
        {
            var key = BuildDeduplicationKey(tx);
            if (!string.IsNullOrWhiteSpace(tx.ExternalId))
            {
                if (seenExternalIds.Add(key))
                {
                    newItems.Add(tx);
                }
                else
                {
                    skipped++;
                }
            }
            else if (existingCompositeCounts.TryGetValue(key, out var remaining) && remaining > 0)
            {
                existingCompositeCounts[key] = remaining - 1;
                skipped++;
            }
            else
            {
                newItems.Add(tx);
            }
        }

        return (newItems, skipped);
    }

    private static int GetSameDaySortRank(string type) => type.Trim().ToLowerInvariant() switch
    {
        "compra" or "aporte" => 0,
        "bonificação" or "bonificacao" or "desdobramento" or "grupamento" => 1,
        "venda" or "retirada" => 2,
        _ => 3
    };

    public static List<PortfolioAsset> ConsolidatePositions(
        string ownerId,
        IEnumerable<PortfolioTransaction> transactions,
        IReadOnlyDictionary<string, PortfolioAsset>? existingAssets = null,
        ConsolidationMarketContext? marketContext = null)
    {
        var ordered = transactions
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => GetSameDaySortRank(t.Type))
            .ThenBy(t => t.CreatedAt ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var accumulators = new Dictionary<string, PositionAccumulator>(StringComparer.OrdinalIgnoreCase);
        var txsByTicker = new Dictionary<string, List<PortfolioTransaction>>(StringComparer.OrdinalIgnoreCase);

        var usdBrlFallback = marketContext?.UsdBrlRate is > 1.0 ? marketContext.UsdBrlRate : 5.72;

        foreach (var tx in ordered)
        {
            var ticker = tx.Ticker!.Trim().ToUpperInvariant();
            if (!txsByTicker.TryGetValue(ticker, out var tickerTxs))
            {
                tickerTxs = [];
                txsByTicker[ticker] = tickerTxs;
            }
            tickerTxs.Add(tx);

            var normalizedClass = PortfolioConstants.NormalizeAssetClass(tx.AssetClass);
            var normalizedCurrency = PortfolioConstants.NormalizeCurrency(tx.Currency, tx.AssetClass);

            if (!accumulators.TryGetValue(ticker, out var acc))
            {
                PortfolioAsset? prev = null;
                existingAssets?.TryGetValue(ticker, out prev);
                var resolvedCurrency = !string.IsNullOrWhiteSpace(tx.Currency)
                    ? normalizedCurrency
                    : (prev?.Currency ?? normalizedCurrency);
                var resolvedFx = resolvedCurrency.Equals("USD", StringComparison.OrdinalIgnoreCase)
                    ? (prev?.FxRate is > 1.5 ? prev.FxRate : usdBrlFallback)
                    : 1.0;

                acc = new PositionAccumulator(
                    Ticker: ticker,
                    Name: prev?.Name ?? ticker,
                    AssetClass: string.IsNullOrWhiteSpace(tx.AssetClass) ? (prev?.AssetClass ?? "Ações BR") : normalizedClass,
                    Sector: prev?.Sector ?? "Outros",
                    Currency: resolvedCurrency,
                    CurrentPrice: prev?.CurrentPrice ?? 0,
                    FxRate: resolvedFx,
                    TargetPct: prev?.TargetPct,
                    CustomProductId: tx.CustomProductId ?? prev?.CustomProductId,
                    YieldCurve: tx.YieldCurve ?? prev?.YieldCurve,
                    ManualBalanceBrl: prev?.ManualBalanceBrl,
                    DailyChangePct: prev?.DailyChangePct);
                accumulators[ticker] = acc;
            }
            else if (acc.YieldCurve is null && tx.YieldCurve is not null)
            {
                acc.YieldCurve = tx.YieldCurve;
            }

            if (acc.YieldCurve is null && !string.IsNullOrWhiteSpace(tx.Notes))
            {
                acc.YieldCurve = FixedIncomeYieldEngine.TryExtractCurveFromText(tx.Notes);
            }

            var qty = Math.Abs(tx.Quantity ?? 0);
            var totalWithFees = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);
            var isNonListed = IsNonListedAssetClass(acc.AssetClass);
            var isUsd = acc.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0)
                {
                    acc.Quantity += qty;
                    if (isUsd)
                    {
                        var nativeCost = tx.UnitPrice is > 0
                            ? (qty * tx.UnitPrice.Value) + Math.Abs(tx.FeesBrl)
                            : totalWithFees;
                        // Detect legacy USD transactions where TotalBrl was stored in USD without FX conversion
                        var rawTotal = Math.Abs(tx.TotalBrl);
                        var expectedNative = tx.UnitPrice is > 0 ? qty * tx.UnitPrice.Value : rawTotal;
                        var looksLikeUnconvertedUsd = expectedNative > 0 &&
                            Math.Abs(rawTotal - expectedNative) / expectedNative < 0.05;
                        var brlCost = looksLikeUnconvertedUsd ? nativeCost * acc.FxRate : totalWithFees;

                        acc.InvestedNative += nativeCost;
                        acc.InvestedBrl += brlCost;
                        acc.AvgPrice = acc.Quantity > 0 ? acc.InvestedNative / acc.Quantity : 0;
                    }
                    else
                    {
                        acc.InvestedNative += totalWithFees;
                        acc.InvestedBrl += totalWithFees;
                        acc.AvgPrice = acc.Quantity > 0 ? acc.InvestedBrl / acc.Quantity : 0;
                    }

                    // Never freeze CurrentPrice to the first historical aporte for non-listed classes (Previdência/Renda Fixa/Tesouro)
                    if (!isNonListed && acc.CurrentPrice <= 0 && tx.UnitPrice is > 0)
                    {
                        acc.CurrentPrice = tx.UnitPrice.Value;
                    }
                }
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0 && acc.Quantity > 0)
                {
                    var soldQty = Math.Min(qty, acc.Quantity);
                    var proportionRemaining = (acc.Quantity - soldQty) / acc.Quantity;
                    acc.Quantity = Math.Max(0, acc.Quantity - soldQty);
                    acc.InvestedNative = acc.Quantity <= 1e-8 ? 0 : acc.InvestedNative * proportionRemaining;
                    acc.InvestedBrl = acc.Quantity <= 1e-8 ? 0 : acc.InvestedBrl * proportionRemaining;
                    acc.AvgPrice = acc.Quantity <= 1e-8
                        ? 0
                        : (isUsd ? acc.InvestedNative / acc.Quantity : acc.InvestedBrl / acc.Quantity);
                }
            }
            else if (tx.Type.Equals("Desdobramento", StringComparison.OrdinalIgnoreCase))
            {
                if (acc.Quantity > 0)
                {
                    if (tx.EventFactor is > 0)
                    {
                        acc.Quantity *= tx.EventFactor.Value;
                    }
                    else if (qty > 0)
                    {
                        acc.Quantity += qty;
                    }

                    acc.AvgPrice = acc.Quantity > 1e-8
                        ? (isUsd ? acc.InvestedNative / acc.Quantity : acc.InvestedBrl / acc.Quantity)
                        : 0;
                }
            }
            else if (tx.Type.Equals("Grupamento", StringComparison.OrdinalIgnoreCase))
            {
                if (acc.Quantity > 0)
                {
                    if (tx.EventFactor is > 0 and < 1)
                    {
                        acc.Quantity *= tx.EventFactor.Value;
                    }
                    else if (tx.EventFactor is > 1)
                    {
                        acc.Quantity /= tx.EventFactor.Value;
                    }
                    else if (qty > 0)
                    {
                        acc.Quantity = Math.Max(0, acc.Quantity - qty);
                    }

                    acc.AvgPrice = acc.Quantity > 1e-8
                        ? (isUsd ? acc.InvestedNative / acc.Quantity : acc.InvestedBrl / acc.Quantity)
                        : 0;
                }
            }
            else if (tx.Type.Equals("Bonificação", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Bonificacao", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0)
                {
                    acc.Quantity += qty;
                    if (totalWithFees > 0)
                    {
                        acc.InvestedNative += totalWithFees;
                        acc.InvestedBrl += isUsd ? totalWithFees * acc.FxRate : totalWithFees;
                    }

                    acc.AvgPrice = acc.Quantity > 1e-8
                        ? (isUsd ? acc.InvestedNative / acc.Quantity : acc.InvestedBrl / acc.Quantity)
                        : 0;
                }
            }
        }

        var asOfDate = marketContext?.AsOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var cdiPct = marketContext?.CdiAnnualPct ?? FixedIncomeYieldEngine.DefaultCdiAnnualPct;
        var ipcaPct = marketContext?.IpcaAnnualPct ?? FixedIncomeYieldEngine.DefaultIpcaAnnualPct;
        var historicalCdi = marketContext?.HistoricalDailyCdiPct;
        var historicalIpca = marketContext?.HistoricalMonthlyIpcaPct;
        var treasuryPrices = marketContext?.TreasuryUnitPrices;

        var now = DateTimeOffset.UtcNow.ToString("O");
        var result = new List<PortfolioAsset>();
        foreach (var acc in accumulators.Values)
        {
            var isFixedIncome = acc.AssetClass.Equals("Renda Fixa", StringComparison.OrdinalIgnoreCase);
            var isTreasury = acc.AssetClass.Equals("Tesouro", StringComparison.OrdinalIgnoreCase);
            var isPrevidencia = acc.AssetClass.Equals("Previdência / Outros", StringComparison.OrdinalIgnoreCase);
            var isUsd = acc.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

            var resolvedCurve = acc.YieldCurve ?? FixedIncomeYieldEngine.TryExtractCurveFromText(acc.Name);
            double effectiveQuantity = acc.Quantity;
            double effectiveInvested = acc.InvestedBrl;
            double effectivePrice;
            double balanceBrl;
            double? investedNative = null;
            double? balanceNative = null;
            FixedIncomeAccrualResult? yieldMetrics = null;

            var assetTxs = txsByTicker.GetValueOrDefault(acc.Ticker) ?? [];
            DateOnly? earliestTxDate = null;
            foreach (var tx in assetTxs)
            {
                if (DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    earliestTxDate = d;
                    break;
                }
            }

            if (isFixedIncome || (isPrevidencia && resolvedCurve is not null) || (!isTreasury && resolvedCurve is not null))
            {
                var curve = resolvedCurve ?? new YieldCurveConfig("pct_cdi", 100.0, "CDI");
                acc.YieldCurve = curve;
                var detailed = FixedIncomeYieldEngine.ComputeDetailedAccrual(
                    assetTxs,
                    curve,
                    asOfDate,
                    cdiPct,
                    ipcaPct,
                    historicalCdi,
                    historicalIpca,
                    acc.Ticker,
                    acc.Name);

                if (acc.ManualBalanceBrl is > 0)
                {
                    balanceBrl = Math.Round(acc.ManualBalanceBrl.Value, 2);
                    effectiveInvested = detailed.RemainingPrincipalBrl > 0 ? detailed.RemainingPrincipalBrl : acc.InvestedBrl;
                    yieldMetrics = FixedIncomeYieldEngine.ComputeYieldMetricsFromBalances(
                        balanceBrl,
                        effectiveInvested,
                        earliestTxDate,
                        asOfDate,
                        acc.Ticker,
                        acc.Name);
                }
                else
                {
                    balanceBrl = detailed.GrossBalanceBrl;
                    effectiveInvested = detailed.RemainingPrincipalBrl > 0 ? detailed.RemainingPrincipalBrl : acc.InvestedBrl;
                    yieldMetrics = detailed;
                }

                if (balanceBrl <= 0.01 && acc.Quantity <= 1e-8) continue;
                effectiveQuantity = Math.Max(effectiveQuantity, effectiveInvested > 0 ? effectiveInvested : balanceBrl);
                effectivePrice = effectiveQuantity > 1e-8 ? balanceBrl / effectiveQuantity : 1.0;
                investedNative = Math.Round(effectiveInvested, 2);
                balanceNative = balanceBrl;
            }
            else if (isTreasury)
            {
                if (acc.Quantity <= 1e-8) continue;
                if (acc.ManualBalanceBrl is > 0)
                {
                    balanceBrl = Math.Round(acc.ManualBalanceBrl.Value, 2);
                    effectivePrice = balanceBrl / acc.Quantity;
                }
                else if (TryResolveTreasuryPu(treasuryPrices, acc.Ticker, out var pu))
                {
                    effectivePrice = pu;
                    balanceBrl = Math.Round(acc.Quantity * pu, 2);
                }
                else
                {
                    effectivePrice = acc.CurrentPrice > 0 ? acc.CurrentPrice : acc.AvgPrice;
                    balanceBrl = Math.Round(acc.Quantity * effectivePrice, 2);
                }

                yieldMetrics = FixedIncomeYieldEngine.ComputeYieldMetricsFromBalances(
                    balanceBrl,
                    effectiveInvested,
                    earliestTxDate,
                    asOfDate,
                    acc.Ticker,
                    acc.Name);
                investedNative = Math.Round(effectiveInvested, 2);
                balanceNative = balanceBrl;
            }
            else if (isPrevidencia)
            {
                if (acc.Quantity <= 1e-8 && acc.InvestedBrl <= 0.01) continue;
                balanceBrl = acc.ManualBalanceBrl is > 0
                    ? Math.Round(acc.ManualBalanceBrl.Value, 2)
                    : Math.Round(acc.InvestedBrl, 2);
                effectivePrice = acc.Quantity > 1e-8 ? balanceBrl / acc.Quantity : balanceBrl;
                yieldMetrics = FixedIncomeYieldEngine.ComputeYieldMetricsFromBalances(
                    balanceBrl,
                    effectiveInvested,
                    earliestTxDate,
                    asOfDate,
                    acc.Ticker,
                    acc.Name);
                investedNative = Math.Round(effectiveInvested, 2);
                balanceNative = balanceBrl;
            }
            else
            {
                if (acc.Quantity <= 1e-8) continue;
                effectivePrice = acc.CurrentPrice > 0 ? acc.CurrentPrice : acc.AvgPrice;
                balanceNative = Math.Round(acc.Quantity * effectivePrice, 2);
                balanceBrl = Math.Round(balanceNative.Value * acc.FxRate, 2);
                investedNative = isUsd ? Math.Round(acc.InvestedNative, 2) : Math.Round(effectiveInvested, 2);
            }

            var avgPrice = effectiveQuantity > 1e-8
                ? (isUsd && investedNative.HasValue ? investedNative.Value / effectiveQuantity : effectiveInvested / effectiveQuantity)
                : acc.AvgPrice;
            var profile = AssetDisplayProfileResolver.ForAssetClass(acc.AssetClass);
            var dailyChangePct = profile.HasDailyChange ? acc.DailyChangePct : null;

            AssetProfitabilityMetrics profMetrics;
            if (isFixedIncome || (isPrevidencia && resolvedCurve is not null) || (!isTreasury && resolvedCurve is not null))
            {
                var variationPct = PortfolioProfitabilityEngine.ComputeVariationPct(balanceBrl, effectiveInvested);
                var twrPct = yieldMetrics?.TwrProfitabilityPct ?? variationPct;
                profMetrics = new AssetProfitabilityMetrics(variationPct, twrPct, 0.0, "twr_daily");
            }
            else if (isTreasury)
            {
                IReadOnlyDictionary<string, double>? treasuryHistory = null;
                if (marketContext?.HistoricalMonthlyTreasuryPu is not null)
                {
                    marketContext.HistoricalMonthlyTreasuryPu.TryGetValue(acc.Ticker, out treasuryHistory);
                }
                profMetrics = PortfolioProfitabilityEngine.ComputeTreasuryProfitability(
                    assetTxs,
                    effectivePrice,
                    balanceBrl,
                    effectiveInvested,
                    treasuryHistory,
                    asOfDate);
            }
            else if (isPrevidencia)
            {
                var variationPct = PortfolioProfitabilityEngine.ComputeVariationPct(balanceBrl, effectiveInvested);
                profMetrics = new AssetProfitabilityMetrics(variationPct, variationPct, 0.0, "twr_daily");
            }
            else
            {
                List<HistoricalDividendEvent>? corpDivs = null;
                marketContext?.CorporateDividendsByTicker?.TryGetValue(acc.Ticker, out corpDivs);
                IReadOnlyDictionary<string, double>? monthlyCloses = null;
                marketContext?.MonthlyClosesByTicker?.TryGetValue(acc.Ticker, out monthlyCloses);
                List<HistoricalSplitEvent>? corpSplits = null;
                marketContext?.CorporateSplitsByTicker?.TryGetValue(acc.Ticker, out corpSplits);

                profMetrics = PortfolioProfitabilityEngine.ComputeListedAssetProfitability(
                    assetTxs,
                    balanceBrl,
                    effectiveInvested,
                    acc.FxRate,
                    isUsd,
                    asOfDate,
                    currentPriceNative: effectivePrice,
                    corporateDividends: corpDivs,
                    monthlyClosesNative: monthlyCloses,
                    monthlyUsdBrl: marketContext?.MonthlyUsdBrl,
                    corporateSplits: corpSplits,
                    assetClass: acc.AssetClass,
                    ticker: acc.Ticker);
            }

            result.Add(new PortfolioAsset(
                Id: SanitizeDocId(acc.Ticker),
                OwnerId: ownerId,
                Ticker: acc.Ticker,
                Name: acc.Name,
                AssetClass: acc.AssetClass,
                Sector: acc.Sector,
                Currency: acc.Currency,
                Quantity: Math.Round(effectiveQuantity, 8),
                AvgPrice: Math.Round(avgPrice, 4),
                CurrentPrice: Math.Round(effectivePrice, 4),
                FxRate: acc.FxRate,
                BalanceBrl: balanceBrl,
                InvestedBrl: Math.Round(effectiveInvested, 2),
                TargetPct: acc.TargetPct,
                CustomProductId: acc.CustomProductId,
                YieldCurve: acc.YieldCurve,
                UpdatedAt: now,
                ManualBalanceBrl: acc.ManualBalanceBrl,
                DisplayProfile: profile,
                DailyChangePct: dailyChangePct,
                InvestedNative: investedNative,
                BalanceNative: balanceNative,
                GrossProfitBrl: yieldMetrics?.GrossProfitBrl,
                GrossProfitPct: yieldMetrics?.GrossProfitPct,
                EstimatedIrRatePct: yieldMetrics?.EstimatedIrRatePct,
                EstimatedIrBrl: yieldMetrics?.EstimatedIrBrl,
                NetBalanceBrl: yieldMetrics?.NetBalanceBrl,
                NetProfitBrl: yieldMetrics?.NetProfitBrl,
                NetProfitPct: yieldMetrics?.NetProfitPct,
                VariationPct: profMetrics.VariationPct,
                ProfitabilityPct: profMetrics.ProfitabilityPct,
                TotalDividendsBrl: profMetrics.TotalDividendsBrl,
                ProfitabilityMethod: profMetrics.ProfitabilityMethod));
        }

        return result.OrderByDescending(a => a.BalanceBrl).ToList();
    }

    public static PortfolioConsolidatedSummary BuildConsolidatedSummary(
        IEnumerable<PortfolioTransaction> transactions,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        DateOnly? asOfDate = null,
        ConsolidationMarketContext? marketContext = null)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var totalBalance = Math.Round(consolidatedAssets.Sum(a => a.BalanceBrl), 2);
        var totalInvested = Math.Round(consolidatedAssets.Sum(a => a.InvestedBrl), 2);
        var totalProfit = Math.Round(totalBalance - totalInvested, 2);
        var totalProfitPct = totalInvested > 0 ? Math.Round((totalProfit / totalInvested) * 100.0, 2) : 0.0;
        var effectiveAsOf = asOfDate ?? marketContext?.AsOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var txList = transactions as IReadOnlyList<PortfolioTransaction> ?? transactions.ToList();
        var classTwrOverrides = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var fiAssets = consolidatedAssets
            .Where(a => a.AssetClass.Equals("Renda Fixa", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var fiClassTwr = PortfolioProfitabilityEngine.ComputeFixedIncomeClassTwrPct(
            fiAssets,
            txList,
            effectiveAsOf,
            marketContext);
        if (fiClassTwr.HasValue)
        {
            classTwrOverrides["Renda Fixa"] = fiClassTwr.Value;
        }

        // True class-level TWR (including closed/sold positions) for all listed asset classes
        foreach (var listedClass in consolidatedAssets
                     .Select(a => a.AssetClass)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Where(c => !IsNonListedAssetClass(c)))
        {
            var classAssets = consolidatedAssets
                .Where(a => a.AssetClass.Equals(listedClass, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var classTwr = PortfolioProfitabilityEngine.ComputeListedClassTwrPct(
                listedClass,
                txList,
                classAssets,
                effectiveAsOf,
                marketContext);
            if (classTwr.HasValue)
            {
                classTwrOverrides[listedClass] = classTwr.Value;
            }
        }

        var classSummaries = PortfolioProfitabilityEngine.BuildClassSummaries(consolidatedAssets, classTwrOverrides);
        var dividendsSummary = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(
            txList,
            consolidatedAssets,
            effectiveAsOf,
            marketContext);
        var totalProfitabilityPct = PortfolioProfitabilityEngine.ComputePortfolioProfitabilityPct(
            consolidatedAssets,
            totalProfitPct);

        var parsedTxs = txList
            .Select(t => (Tx: t, Ok: DateOnly.TryParseExact(t.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d), Date: d))
            .Where(x => x.Ok)
            .OrderBy(x => x.Date)
            .ToList();

        if (parsedTxs.Count == 0)
        {
            return new PortfolioConsolidatedSummary(
                TotalBalanceBrl: totalBalance,
                TotalInvestedBrl: totalInvested,
                TotalProfitBrl: totalProfit,
                TotalProfitPct: totalProfitPct,
                FirstTransactionDate: null,
                MonthlyHistory: [],
                UpdatedAt: now,
                TotalVariationPct: totalProfitPct,
                TotalProfitabilityPct: totalProfitabilityPct,
                ClassSummaries: classSummaries,
                MonthlyProfitability: [],
                DividendsSummary: dividendsSummary);
        }

        var firstDate = parsedTxs[0].Date;
        var endDate = asOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
        if (parsedTxs[^1].Date > endDate)
        {
            endDate = parsedTxs[^1].Date;
        }

        var netFlowByMonth = new Dictionary<(int Year, int Month), double>();
        foreach (var (tx, _, dt) in parsedTxs)
        {
            var ym = (dt.Year, dt.Month);
            var delta = 0.0;
            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                delta = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                delta = -Math.Abs(tx.TotalBrl);
            }

            if (Math.Abs(delta) > 0)
            {
                netFlowByMonth[ym] = netFlowByMonth.GetValueOrDefault(ym) + delta;
            }
        }

        var months = new List<(int Year, int Month, double CumInvested)>();
        var cursor = new DateOnly(firstDate.Year, firstDate.Month, 1);
        var endMonth = new DateOnly(endDate.Year, endDate.Month, 1);
        var runningInvested = 0.0;

        while (cursor <= endMonth)
        {
            runningInvested = Math.Max(0, runningInvested + netFlowByMonth.GetValueOrDefault((cursor.Year, cursor.Month)));
            months.Add((cursor.Year, cursor.Month, runningInvested));
            cursor = cursor.AddMonths(1);
        }

        var history = new List<MonthlyWealthPoint>(months.Count);
        var finalInvestedScale = months.Count > 0 && months[^1].CumInvested > 0 && totalInvested > 0
            ? totalInvested / months[^1].CumInvested
            : 1.0;

        for (var i = 0; i < months.Count; i++)
        {
            var (year, month, rawCumInv) = months[i];
            var isLast = i == months.Count - 1;
            var progress = months.Count > 1 ? (double)i / (months.Count - 1) : 1.0;

            var investedPoint = isLast
                ? totalInvested
                : Math.Round(rawCumInv * finalInvestedScale, 2);

            var gainFactor = 1.0 + ((totalProfitPct / 100.0) * Math.Pow(progress, 1.15));
            var wealthPoint = isLast
                ? totalBalance
                : Math.Round(Math.Max(0, investedPoint * gainFactor), 2);

            var ymStr = $"{year:D4}-{month:D2}";
            var label = $"{PtMonthAbbr[month - 1]}/{year % 100:D2}";
            history.Add(new MonthlyWealthPoint(ymStr, label, wealthPoint, investedPoint));
        }

        var monthlyProfitability = PortfolioProfitabilityEngine.BuildMonthlyProfitability(
            history,
            firstDate,
            endDate,
            totalProfitabilityPct,
            marketContext?.HistoricalDailyCdiPct,
            marketContext?.CdiAnnualPct ?? FixedIncomeYieldEngine.DefaultCdiAnnualPct);

        return new PortfolioConsolidatedSummary(
            TotalBalanceBrl: totalBalance,
            TotalInvestedBrl: totalInvested,
            TotalProfitBrl: totalProfit,
            TotalProfitPct: totalProfitPct,
            FirstTransactionDate: firstDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            MonthlyHistory: history,
            UpdatedAt: now,
            TotalVariationPct: totalProfitPct,
            TotalProfitabilityPct: totalProfitabilityPct,
            ClassSummaries: classSummaries,
            MonthlyProfitability: monthlyProfitability,
            DividendsSummary: dividendsSummary);
    }

    private static bool TryResolveTreasuryPu(
        IReadOnlyDictionary<string, double>? treasuryPrices,
        string ticker,
        out double pu)
    {
        pu = 0;
        if (treasuryPrices is null || treasuryPrices.Count == 0) return false;
        if (treasuryPrices.TryGetValue(ticker, out var exact) && exact > 0)
        {
            pu = exact;
            return true;
        }

        var compact = ticker.Replace("-", "").Replace(" ", "").Replace("+", "").ToUpperInvariant();
        foreach (var (k, v) in treasuryPrices)
        {
            if (v <= 0) continue;
            var keyCompact = k.Replace("-", "").Replace(" ", "").Replace("+", "").ToUpperInvariant();
            if (keyCompact.Equals(compact, StringComparison.OrdinalIgnoreCase))
            {
                pu = v;
                return true;
            }
        }
        return false;
    }

    private static bool IsNonListedAssetClass(string assetClass) =>
        assetClass.Equals("Renda Fixa", StringComparison.OrdinalIgnoreCase) ||
        assetClass.Equals("Tesouro", StringComparison.OrdinalIgnoreCase) ||
        assetClass.Equals("Previdência / Outros", StringComparison.OrdinalIgnoreCase);

    private sealed class PositionAccumulator(
        string Ticker,
        string Name,
        string AssetClass,
        string Sector,
        string Currency,
        double CurrentPrice,
        double FxRate,
        double? TargetPct,
        string? CustomProductId,
        YieldCurveConfig? YieldCurve,
        double? ManualBalanceBrl,
        double? DailyChangePct)
    {
        public string Ticker { get; } = Ticker;
        public string Name { get; } = Name;
        public string AssetClass { get; } = AssetClass;
        public string Sector { get; } = Sector;
        public string Currency { get; } = Currency;
        public double Quantity { get; set; }
        public double AvgPrice { get; set; }
        public double CurrentPrice { get; set; } = CurrentPrice;
        public double FxRate { get; } = FxRate;
        public double InvestedNative { get; set; }
        public double InvestedBrl { get; set; }
        public double? TargetPct { get; } = TargetPct;
        public string? CustomProductId { get; } = CustomProductId;
        public YieldCurveConfig? YieldCurve { get; set; } = YieldCurve;
        public double? ManualBalanceBrl { get; } = ManualBalanceBrl;
        public double? DailyChangePct { get; } = DailyChangePct;
    }
}
