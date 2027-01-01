using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

public sealed record MonthlyDistribution(string Record, string Pay, decimal Rate, string Id, string Kind = "Rendimento");
public sealed record CorroboratedMonth(string Symbol, string Isin, string Month, MonthlyDistribution[] Events, decimal Close, string CloseDay)
{
    public bool Matches(IEnumerable<IncomeRight> rights, decimal paid)
    {
        var actual = rights.ToArray();
        if (Events.Length == 0 || actual.Length != Events.Length || paid <= 0 ||
            actual.Any(r => r.Ticker != Symbol || r.Currency != "BRL" ||
                r.Status is not ("paid" or "linked") || r.NetBrl is not > 0 || r.Quantity <= 0)) return false;
        if (actual.Sum(r => (decimal)r.NetBrl!.Value) != paid) return false;
        return Events.Select(e => (e.Record, e.Pay, e.Rate, e.Kind)).Order()
            .SequenceEqual(actual.Select(r => (r.RecordDate, r.PaymentDate!, (decimal)r.UnitNative, r.Type)).Order());
    }
}

public sealed record BankMark(string Owner, string Symbol, DateOnly Day, double Gross, double Net, string Digest,
    FixedIncomeStatement? Statement = null);

/// One instant for a whole operation. Explicit market cutoffs take precedence.
public readonly record struct ConsolidationTime(DateTimeOffset Instant, DateOnly BusinessDate)
{
    public string Timestamp => Instant.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

public sealed record ConsolidationMarketContext(
    double CdiAnnualPct = FixedIncomeYieldEngine.DefaultCdiAnnualPct,
    double IpcaAnnualPct = FixedIncomeYieldEngine.DefaultIpcaAnnualPct,
    IReadOnlyDictionary<string, double>? TreasuryUnitPrices = null,
    DateOnly? AsOfDate = null,
    IReadOnlyDictionary<DateOnly, double>? HistoricalDailyCdiPct = null,
    IReadOnlyDictionary<(int Year, int Month), double>? HistoricalMonthlyIpcaPct = null,
    double UsdBrlRate = 0,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? HistoricalMonthlyTreasuryPu = null,
    IReadOnlyDictionary<string, List<HistoricalDividendEvent>>? CorporateDividendsByTicker = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? MonthlyClosesByTicker = null,
    IReadOnlyDictionary<string, double>? MonthlyUsdBrl = null,
    IReadOnlyDictionary<string, List<HistoricalSplitEvent>>? CorporateSplitsByTicker = null,
    IReadOnlyList<CorporateEventOverride>? IncomeOverrides = null,
    string FxSource = "sgs1.monthly",
    // Tickers whose income history nobody can call complete. The others keep their own coverage.
    IReadOnlySet<string>? IncomeUnavailable = null, bool RawCloseBasis = false,
    IReadOnlySet<string>? RawCloseTickers = null,
    IReadOnlyDictionary<string, IReadOnlySet<string>>? IncomeMonths = null,
    IReadOnlyDictionary<DateOnly, double>? DailyPtaxSales = null,
    IReadOnlyDictionary<(string Symbol, string Month), double>? SupplementalUsdCloses = null,
    IReadOnlyDictionary<(string Symbol, string Month), CorroboratedMonth>? EstimatedMonths = null,
    IReadOnlyDictionary<(string Symbol, DateOnly Day), decimal>? DailyBrlPrices = null,
    IReadOnlyDictionary<(string Owner, string Symbol, DateOnly Day), decimal>? InvestorRdbBalances = null,
    TwrPayments? InvestorPayments = null,
    TwrConversionProjection? InvestorConversions = null,
    IReadOnlyList<BankMark>? BankMarks = null,
    // Owner-scoped. Keyed by upper-case ticker and the last day of the quoted month.
    IReadOnlyDictionary<(string Symbol, DateOnly Day), decimal>? PlanQuotes = null,
    // Owner-scoped contracts. A position without a curve of its own takes the contract's.
    IReadOnlyList<CustomProduct>? Products = null,
    // Monthly closes restated for every later split. Ledger quantities are as of each month.
    bool SplitAdjustedCloses = false,
    // Start of the range the market feed answered for each ticker, and the tickers it did not answer for.
    IReadOnlyDictionary<string, DateOnly>? SplitCoverageFrom = null,
    IReadOnlySet<string>? SplitFeedFailed = null,
    // Redemption price of each Treasury bond by day, under every ticker that names only that bond.
    IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>? DailyTreasuryPu = null,
    // Documented distributions of the tickers in the ledger. They only tell when a right was paid.
    IReadOnlyList<PaymentEvidence>? PaymentEvidence = null,
    // Symbols the daily price release never had: their first price can come after days at the ledger cost.
    IReadOnlySet<string>? UnreleasedPrices = null,
    // Tickers of IncomeUnavailable whose source did answer, with what the dividend archive could not confirm in it.
    // An empty list means the two agree. Only the daily return reads it.
    IReadOnlyDictionary<string, IReadOnlyList<IncomeDoubt>>? IncomeDoubts = null,
    // For each listed ticker, null when a source that can confirm its income answered, or why none did.
    // Only the income book reads it. Without the ticker, IncomeUnavailable and the events tell.
    IReadOnlyDictionary<string, string?>? IncomeGaps = null,
    // Calendar of B3, for the days its assets have a price. Without it, the bank business days.
    TradingSessions? ExchangeSessions = null);

/// One documented distribution that the collected events do not have, or state differently.
public sealed record IncomeDoubt(DateOnly Record, DateOnly Pay);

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

    public static int GetSameDaySortRank(string type) => type.Trim().ToLowerInvariant() switch
    {
        "compra" or "aporte" => 0,
        "bonificação" or "bonificacao" or "desdobramento" or "grupamento" => 1,
        "venda" or "retirada" => 2,
        _ => 3
    };

    public static List<PortfolioAsset> ConsolidatePositions(
        ConsolidationTime time,
        string ownerId,
        IEnumerable<PortfolioTransaction> transactions,
        IReadOnlyDictionary<string, PortfolioAsset>? existingAssets = null,
        ConsolidationMarketContext? marketContext = null)
    {
        var ordered = ConversionLedger.Resolve(transactions)
            .Where(t => !string.IsNullOrWhiteSpace(t.Ticker) && t.Status is not ("Cancelado" or "Cancelada"))
            .OrderBy(t => t.Date, StringComparer.Ordinal)
            .ThenBy(t => GetSameDaySortRank(t.Type))
            .ThenBy(t => t.CreatedAt ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        var accumulators = new Dictionary<string, PositionAccumulator>(StringComparer.OrdinalIgnoreCase);
        var txsByTicker = new Dictionary<string, List<PortfolioTransaction>>(StringComparer.OrdinalIgnoreCase);

        var usdBrlFallback = marketContext?.UsdBrlRate ?? 0;
        var unknownCost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ptaxCost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A contract only speaks for the ticker it was registered under, and only when it is the single one with that id.
        var contracts = (marketContext?.Products ?? []).Where(p => p.OwnerId == ownerId).ToLookup(p => p.Id);
        CustomProduct? Contract(string? id, string ticker) =>
            id != null && contracts[id].Take(2).ToArray() is [var one] &&
            string.Equals(one.Code.Trim(), ticker, StringComparison.OrdinalIgnoreCase) ? one : null;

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
                    YieldCurve: prev?.Pricing?.Version > 0 ? prev.YieldCurve : tx.YieldCurve ?? prev?.YieldCurve,
                    ManualBalanceBrl: prev?.ManualBalanceBrl,
                    DailyChangePct: prev?.DailyChangePct);
                accumulators[ticker] = acc;
            }
            else if (acc.YieldCurve is null && tx.YieldCurve is not null)
            {
                acc.YieldCurve = tx.YieldCurve;
            }

            // Below the row's own curve, above a curve guessed from free text.
            if (acc.YieldCurve is null && Contract(tx.CustomProductId ?? acc.CustomProductId, ticker) is { } contract &&
                new YieldCurveConfig(contract.CurveType, contract.RateValue) is var agreed && AssetPricing.Valid(agreed))
                acc.YieldCurve = agreed;

            if (acc.YieldCurve is null && !string.IsNullOrWhiteSpace(tx.Notes))
            {
                acc.YieldCurve = FixedIncomeYieldEngine.TryExtractCurveFromText(tx.Notes);
            }

            var qty = Math.Abs(tx.Quantity ?? 0);
            var totalWithFees = Math.Abs(tx.TotalBrl) + Math.Abs(tx.FeesBrl);

            var isUsd = acc.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                if (qty > 0)
                {
                    acc.Quantity += qty;
                    if (isUsd)
                    {
                        var nativeCost = qty * (tx.UnitPrice ?? 0);
                        var raw = Math.Abs(tx.TotalBrl);
                        var ambiguous = nativeCost <= 0 || raw <= 0 || Math.Abs(raw - nativeCost) < 0.05 * nativeCost;
                        var fx = ambiguous ? 0 : raw / nativeCost;
                        // An imported row repeats the dollar total. The official selling rate of
                        // the trade date is the only acquisition rate the ledger can prove.
                        if (ambiguous && nativeCost > 0 && tx.Group != "Conversão" &&
                            DateOnly.TryParseExact(tx.Date, "yyyy-MM-dd", out var trade) &&
                            ObservedReturns.PtaxSale(trade, marketContext?.DailyPtaxSales) is { } quote)
                        {
                            fx = (double)quote.Rate;
                            ptaxCost.Add(ticker);
                        }
                        if (fx <= 0 || nativeCost <= 0) unknownCost.Add(ticker);
                        acc.InvestedNative += nativeCost + (fx > 0 ? Math.Abs(tx.FeesBrl) / fx : 0);
                        acc.InvestedBrl += ambiguous ? Math.Round(nativeCost * fx, 2, MidpointRounding.AwayFromZero) + Math.Abs(tx.FeesBrl) : totalWithFees;
                        acc.AvgPrice = acc.Quantity > 0 ? acc.InvestedNative / acc.Quantity : 0;
                    }
                    else
                    {
                        acc.InvestedNative += totalWithFees;
                        acc.InvestedBrl += totalWithFees;
                        acc.AvgPrice = acc.Quantity > 0 ? acc.InvestedBrl / acc.Quantity : 0;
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

        var asOfDate = marketContext?.AsOfDate ?? time.BusinessDate;
        var cdiPct = marketContext?.CdiAnnualPct ?? FixedIncomeYieldEngine.DefaultCdiAnnualPct;
        var ipcaPct = marketContext?.IpcaAnnualPct ?? FixedIncomeYieldEngine.DefaultIpcaAnnualPct;
        var historicalCdi = marketContext?.HistoricalDailyCdiPct;
        var historicalIpca = marketContext?.HistoricalMonthlyIpcaPct;
        var treasuryPrices = marketContext?.TreasuryUnitPrices;

        var now = time.Timestamp;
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

            var unitized = PlanQuotes.Unitized(marketContext, acc.Ticker);
            var planQuote = unitized ? PlanQuotes.Latest(marketContext, acc.Ticker, asOfDate) : null;
            if (unitized)
            {
                var pending = assetTxs.Where(PlanQuotes.Pending).Sum(t => Math.Abs(t.TotalBrl) + Math.Abs(t.FeesBrl));
                if (acc.Quantity <= 1e-8 && pending <= 0.01) continue;
                effectiveInvested += pending;
                effectivePrice = planQuote is { } q ? (double)q.Quote : 0;
                // Without a quote AssetPricing withholds the balance as missing_quote.
                balanceBrl = planQuote == null ? 0 : Math.Round(acc.Quantity * effectivePrice + pending, 2);
                yieldMetrics = FixedIncomeYieldEngine.ComputeYieldMetricsFromBalances(
                    balanceBrl, effectiveInvested, earliestTxDate, asOfDate, acc.Ticker, acc.Name);
                investedNative = Math.Round(effectiveInvested, 2);
                balanceNative = balanceBrl;
            }
            else if (isFixedIncome || (isPrevidencia && resolvedCurve is not null) || (!isTreasury && resolvedCurve is not null))
            {
                var curve = resolvedCurve ?? new YieldCurveConfig("pct_cdi", 100.0, "CDI");
                acc.YieldCurve = resolvedCurve;
                var tax = FixedIncomeYieldEngine.ContractTax(Contract(acc.CustomProductId, acc.Ticker), acc.Ticker, acc.Name);
                var detailed = FixedIncomeYieldEngine.ComputeDetailedAccrual(
                    assetTxs,
                    curve,
                    asOfDate,
                    cdiPct,
                    ipcaPct,
                    historicalCdi,
                    historicalIpca,
                    acc.Ticker,
                    acc.Name, bankMarks: marketContext?.BankMarks, tax: tax,
                    paysInterest: isFixedIncome && FixedIncomeYieldEngine.PaysInterest(Contract(acc.CustomProductId, acc.Ticker)),
                    amortizes: isFixedIncome && FixedIncomeYieldEngine.Amortizes(Contract(acc.CustomProductId, acc.Ticker)));
                // The rows in units know nothing of principal paid back. Once it all is, no cost is left.
                var repaid = detailed.RemainingPrincipalBrl <= 0 && detailed.Ledger?.Payments?.Any(p => p.PrincipalBrl > 0) == true;
                var principal = detailed.RemainingPrincipalBrl > 0 || repaid ? detailed.RemainingPrincipalBrl : acc.InvestedBrl;

                if (acc.ManualBalanceBrl is >= 0)
                {
                    balanceBrl = Math.Round(acc.ManualBalanceBrl.Value, 2);
                    effectiveInvested = principal;
                    yieldMetrics = FixedIncomeYieldEngine.ComputeYieldMetricsFromBalances(
                        balanceBrl,
                        effectiveInvested,
                        earliestTxDate,
                        asOfDate,
                        acc.Ticker,
                        acc.Name, tax);
                }
                else
                {
                    balanceBrl = detailed.GrossBalanceBrl;
                    effectiveInvested = principal;
                    yieldMetrics = detailed;
                }

                if (acc.ManualBalanceBrl == null && balanceBrl <= 0.01 &&
                    (repaid ? detailed.UnmatchedWithdrawalBrl <= 0 : acc.Quantity <= 1e-8)) continue;
                effectiveQuantity = Math.Max(effectiveQuantity, effectiveInvested > 0 ? effectiveInvested : balanceBrl);
                effectivePrice = effectiveQuantity > 1e-8 ? balanceBrl / effectiveQuantity : 1.0;
                investedNative = Math.Round(effectiveInvested, 2);
                balanceNative = balanceBrl;
            }
            else if (isTreasury)
            {
                if (acc.Quantity <= 1e-8) continue;
                if (acc.ManualBalanceBrl is >= 0)
                {
                    balanceBrl = Math.Round(acc.ManualBalanceBrl.Value, 2);
                    effectivePrice = balanceBrl / acc.Quantity;
                }
                // The history is published a day behind the current price and has no row for a
                // month that has just begun. Only a price far from the month's observation is refused.
                else if (TryResolveTreasuryPu(treasuryPrices, acc.Ticker, out var pu) &&
                    (marketContext?.HistoricalMonthlyTreasuryPu is not { Count: > 0 } history ||
                     !history.TryGetValue(acc.Ticker, out var months) ||
                     !months.TryGetValue(asOfDate.ToString("yyyy-MM", CultureInfo.InvariantCulture), out var observed) ||
                     observed > 0 && Math.Abs(observed - pu) <= 0.02 * observed))
                {
                    effectivePrice = pu;
                    balanceBrl = Math.Round(acc.Quantity * pu, 2);
                }
                else
                {
                    effectivePrice = 0;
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
                balanceBrl = acc.ManualBalanceBrl is >= 0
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
                effectivePrice = Math.Max(0, acc.CurrentPrice);
                if (effectivePrice <= 0 && marketContext?.MonthlyClosesByTicker?.TryGetValue(acc.Ticker, out var closes) == true &&
                    closes.TryGetValue(asOfDate.ToString("yyyy-MM", CultureInfo.InvariantCulture), out var close) && close > 0)
                    effectivePrice = close;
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
            if (unitized)
            {
                // Contributions enter at the closing quote, so the quote ratio, corrected for the
                // profile switches, is the time-weighted return since the first contribution.
                var variationPct = PortfolioProfitabilityEngine.ComputeVariationPct(balanceBrl, effectiveInvested);
                var entry = earliestTxDate is { } start ? PlanQuotes.Latest(marketContext, acc.Ticker, start) : null;
                var twrPct = planQuote is { } last && entry is { } initial
                    ? Math.Round((double)(last.Quote / initial.Quote * PlanQuotes.UnitScale(assetTxs) - 1) * 100.0, 2) : variationPct;
                profMetrics = new AssetProfitabilityMetrics(variationPct, twrPct, 0.0,
                    planQuote != null && entry != null ? "plan_quote" : "unavailable");
            }
            else if (isFixedIncome || (isPrevidencia && resolvedCurve is not null) || (!isTreasury && resolvedCurve is not null))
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

            var position = new PortfolioAsset(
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
                ProfitabilityMethod: profMetrics.ProfitabilityMethod,
                FixedIncome: yieldMetrics?.Ledger);
            result.Add(AssetPricing.Evaluate(position, existingAssets?.GetValueOrDefault(acc.Ticker), assetTxs,
                marketContext, asOfDate, unknownCost.Contains(acc.Ticker),
                FixedIncomeYieldEngine.BlocksValuation(yieldMetrics?.UnmatchedWithdrawalBrl ?? 0, assetTxs),
                ptaxCost.Contains(acc.Ticker)));
        }

        return result.OrderByDescending(a => a.BalanceBrl).ToList();
    }

    public static PortfolioConsolidatedSummary BuildConsolidatedSummary(
        ConsolidationTime time,
        IEnumerable<PortfolioTransaction> transactions,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        DateOnly? asOfDate = null,
        ConsolidationMarketContext? marketContext = null, ReturnReport? previous = null)
    {
        var now = time.Timestamp;
        var totalBalance = Math.Round(consolidatedAssets.Sum(a => a.BalanceBrl), 2);
        var totalInvested = Math.Round(consolidatedAssets.Sum(a => a.InvestedBrl), 2);
        var comparable = consolidatedAssets.Where(a => a.Pricing is not { Reason: not null }).ToList();
        var partial = comparable.Count != consolidatedAssets.Count;
        var comparableCost = comparable.Sum(a => a.InvestedBrl);
        var totalProfit = Math.Round(comparable.Sum(a => a.BalanceBrl - a.InvestedBrl), 2);
        var totalProfitPct = comparableCost > 0 ? Math.Round((totalProfit / comparableCost) * 100.0, 2) : 0.0;
        var effectiveAsOf = asOfDate ?? marketContext?.AsOfDate ?? time.BusinessDate;
        var txList = ConversionLedger.Resolve(transactions);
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
        var full = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(txList, consolidatedAssets,
            effectiveAsOf, marketContext, int.MaxValue);
        var book = full.IncomeBook!;
        var dividendsSummary = full with
        {
            Entries = full.Entries.Take(500).ToList(),
            // The totals are of the whole history: a list that was cut is told by RightsTotal, and is not a gap.
            IncomeBook = book with { Rights = book.Rights.Take(500).ToList() }
        };
        var report = ObservedReturns.Build(txList, consolidatedAssets, effectiveAsOf, marketContext, full, previous);
        var summary = ObservedReturns.Project(new PortfolioConsolidatedSummary(
            totalBalance, totalInvested, totalProfit, totalProfitPct,
            txList.Where(t => t.Status is not ("Cancelado" or "Cancelada" or "A Receber") &&
                string.CompareOrdinal(t.Date, report.Through) <= 0).Select(t => t.Date).Min(StringComparer.Ordinal),
            [], now, partial ? null : totalProfitPct, null, classSummaries, null, dividendsSummary), report);
        // The open month is a snapshot of the positions shown in the overview.
        // TWR marks remain independent inputs for performance and closed months.
        if (consolidatedAssets.Count > 0 && report.DailyTwr?.Months.LastOrDefault() is { Provisional: true } current &&
            current.Month == report.Through[..7] && summary.MonthlyHistory.LastOrDefault()?.Month == current.Month &&
            double.IsFinite(totalBalance) && double.IsFinite(totalInvested) && totalBalance > 0)
            summary.MonthlyHistory[^1] = summary.MonthlyHistory[^1] with
            { WealthBrl = totalBalance, InvestedBrl = totalInvested };
        return summary;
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
