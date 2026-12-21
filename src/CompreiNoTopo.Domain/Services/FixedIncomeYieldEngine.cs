using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

public sealed record FixedIncomeAccrualResult(
    double GrossBalanceBrl,
    double RemainingPrincipalBrl,
    double GrossProfitBrl,
    double GrossProfitPct,
    double EstimatedIrRatePct,
    double EstimatedIrBrl,
    double NetBalanceBrl,
    double NetProfitBrl,
    double NetProfitPct,
    double TwrProfitabilityPct = 0.0);

public static partial class FixedIncomeYieldEngine
{
    public const double DefaultCdiAnnualPct = 12.15;
    public const double DefaultIpcaAnnualPct = 4.50;

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*%\s*(?:do\s+)?cdi", RegexOptions.IgnoreCase)]
    private static partial Regex PctCdiRegex();

    [GeneratedRegex(@"ipca\s*\+\s*(\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex IpcaPlusRegex();

    [GeneratedRegex(@"cdi\s*\+\s*(\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex CdiPlusRegex();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*%\s*a\.?a\.?", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixadoRegex();

    [GeneratedRegex(@"\b(LCI|LCA|CRI|CRA|LIG)\b|DEB[EÊ]NTURE\s+INCENTIVADA", RegexOptions.IgnoreCase)]
    private static partial Regex TaxExemptRegex();

    public static bool IsTaxExemptFixedIncome(string? ticker, string? name = null) =>
        (!string.IsNullOrWhiteSpace(ticker) && TaxExemptRegex().IsMatch(ticker)) ||
        (!string.IsNullOrWhiteSpace(name) && TaxExemptRegex().IsMatch(name));

    public static double ResolveRegressiveIrRatePct(int holdingCalendarDays, bool isTaxExempt)
    {
        if (isTaxExempt) return 0.0;
        if (holdingCalendarDays <= 180) return 22.5;
        if (holdingCalendarDays <= 360) return 20.0;
        if (holdingCalendarDays <= 720) return 17.5;
        return 15.0;
    }

    public static YieldCurveConfig? TryExtractCurveFromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var pctCdi = PctCdiRegex().Match(text);
        if (pctCdi.Success && TryParseRate(pctCdi.Groups[1].Value, out var cdiPct))
        {
            return new YieldCurveConfig("pct_cdi", cdiPct, "CDI");
        }

        var ipca = IpcaPlusRegex().Match(text);
        if (ipca.Success && TryParseRate(ipca.Groups[1].Value, out var ipcaSpread))
        {
            return new YieldCurveConfig("ipca_plus", ipcaSpread, "IPCA");
        }

        var cdiPlus = CdiPlusRegex().Match(text);
        if (cdiPlus.Success && TryParseRate(cdiPlus.Groups[1].Value, out var cdiSpread))
        {
            return new YieldCurveConfig("cdi_plus", cdiSpread, "CDI");
        }

        var pre = PrefixadoRegex().Match(text);
        if (pre.Success && TryParseRate(pre.Groups[1].Value, out var preRate))
        {
            return new YieldCurveConfig("prefixado", preRate, "PRE");
        }

        return null;
    }

    public static double ResolveAnnualRate(
        YieldCurveConfig curve,
        double cdiAnnualPct = DefaultCdiAnnualPct,
        double ipcaAnnualPct = DefaultIpcaAnnualPct)
    {
        var cdi = Math.Max(0, cdiAnnualPct) / 100.0;
        var ipca = Math.Max(0, ipcaAnnualPct) / 100.0;
        var rate = Math.Max(0, curve.RateValue);

        return curve.CurveType.Trim().ToLowerInvariant() switch
        {
            "pct_cdi" => cdi * (rate / 100.0),
            "ipca_plus" => (1.0 + ipca) * (1.0 + rate / 100.0) - 1.0,
            "cdi_plus" => (1.0 + cdi) * (1.0 + rate / 100.0) - 1.0,
            "prefixado" => rate / 100.0,
            _ => cdi * (rate > 0 ? rate / 100.0 : 1.0)
        };
    }

    public static int CountBusinessDays(DateOnly start, DateOnly end)
    {
        if (end <= start) return 0;
        var totalDays = end.DayNumber - start.DayNumber;
        var fullWeeks = totalDays / 7;
        var remainder = totalDays % 7;
        var businessDays = fullWeeks * 5;

        var cursor = start.AddDays(fullWeeks * 7);
        for (var i = 0; i < remainder; i++)
        {
            cursor = cursor.AddDays(1);
            if (cursor.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                businessDays++;
            }
        }

        return businessDays;
    }

    public static (double AccruedBalanceBrl, double RemainingPrincipalBrl) ComputeAccruedBalance(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        YieldCurveConfig curve,
        DateOnly asOfDate,
        double cdiAnnualPct = DefaultCdiAnnualPct,
        double ipcaAnnualPct = DefaultIpcaAnnualPct)
    {
        var detailed = ComputeDetailedAccrual(
            orderedAssetTxs,
            curve,
            asOfDate,
            cdiAnnualPct,
            ipcaAnnualPct);
        return (detailed.GrossBalanceBrl, detailed.RemainingPrincipalBrl);
    }

    public static FixedIncomeAccrualResult ComputeDetailedAccrual(
        IReadOnlyList<PortfolioTransaction> orderedAssetTxs,
        YieldCurveConfig curve,
        DateOnly asOfDate,
        double cdiAnnualPct = DefaultCdiAnnualPct,
        double ipcaAnnualPct = DefaultIpcaAnnualPct,
        IReadOnlyDictionary<DateOnly, double>? historicalDailyCdiPct = null,
        IReadOnlyDictionary<(int Year, int Month), double>? historicalMonthlyIpcaPct = null,
        string? ticker = null,
        string? name = null)
    {
        if (orderedAssetTxs.Count == 0)
        {
            return new FixedIncomeAccrualResult(0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        var fallbackAnnualRate = ResolveAnnualRate(curve, cdiAnnualPct, ipcaAnnualPct);
        var curveType = curve.CurveType.Trim().ToLowerInvariant();
        var rateValue = Math.Max(0, curve.RateValue);
        var isTaxExempt = IsTaxExemptFixedIncome(ticker, name);

        List<DateOnly>? sortedBcbDates = null;
        if (historicalDailyCdiPct is { Count: > 0 })
        {
            sortedBcbDates = historicalDailyCdiPct.Keys.OrderBy(d => d).ToList();
        }

        var lots = new List<DepositLot>();
        DateOnly? lastDate = null;
        var twrQuota = 1.0;

        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
            {
                continue;
            }

            if (lastDate.HasValue && txDate > lastDate.Value && lots.Count > 0)
            {
                var factor = ComputeCompoundFactor(
                    lastDate.Value,
                    txDate,
                    curveType,
                    rateValue,
                    fallbackAnnualRate,
                    ipcaAnnualPct,
                    sortedBcbDates,
                    historicalDailyCdiPct,
                    historicalMonthlyIpcaPct);
                if (factor != 1.0)
                {
                    var activeBefore = lots.Sum(l => l.AccruedBrl);
                    if (activeBefore > 0.01)
                    {
                        twrQuota *= factor;
                    }
                    foreach (var lot in lots)
                    {
                        lot.AccruedBrl *= factor;
                    }
                }
            }

            var amount = Math.Abs(tx.TotalBrl);
            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                if (amount > 0)
                {
                    lots.Add(new DepositLot(txDate, amount, amount));
                }
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                if (amount > 0 && lots.Count > 0)
                {
                    ApplyFifoWithdrawal(lots, amount);
                }
            }

            lastDate = txDate;
        }

        if (lastDate.HasValue && asOfDate > lastDate.Value && lots.Count > 0)
        {
            var factor = ComputeCompoundFactor(
                lastDate.Value,
                asOfDate,
                curveType,
                rateValue,
                fallbackAnnualRate,
                ipcaAnnualPct,
                sortedBcbDates,
                historicalDailyCdiPct,
                historicalMonthlyIpcaPct);
            if (factor != 1.0)
            {
                var activeBefore = lots.Sum(l => l.AccruedBrl);
                if (activeBefore > 0.01)
                {
                    twrQuota *= factor;
                }
                foreach (var lot in lots)
                {
                    lot.AccruedBrl *= factor;
                }
            }
        }

        var grossBalance = lots.Sum(l => l.AccruedBrl);
        var principal = lots.Sum(l => l.PrincipalBrl);
        var grossProfit = grossBalance - principal;
        var grossProfitPct = principal > 0 ? (grossProfit / principal) * 100.0 : 0.0;
        var twrProfitabilityPct = Math.Round((twrQuota - 1.0) * 100.0, 2);

        var totalIr = 0.0;
        foreach (var lot in lots)
        {
            var lotGain = Math.Max(0, lot.AccruedBrl - lot.PrincipalBrl);
            if (lotGain <= 0) continue;
            var holdingDays = Math.Max(0, asOfDate.DayNumber - lot.DepositDate.DayNumber);
            var irRatePct = ResolveRegressiveIrRatePct(holdingDays, isTaxExempt);
            totalIr += lotGain * (irRatePct / 100.0);
        }

        var effectiveIrRatePct = grossProfit > 0.0001 ? (totalIr / grossProfit) * 100.0 : 0.0;
        var netBalance = Math.Max(0, grossBalance - totalIr);
        var netProfit = netBalance - principal;
        var netProfitPct = principal > 0 ? (netProfit / principal) * 100.0 : 0.0;

        return new FixedIncomeAccrualResult(
            GrossBalanceBrl: Math.Round(grossBalance, 2),
            RemainingPrincipalBrl: Math.Round(principal, 2),
            GrossProfitBrl: Math.Round(grossProfit, 2),
            GrossProfitPct: Math.Round(grossProfitPct, 2),
            EstimatedIrRatePct: Math.Round(effectiveIrRatePct, 2),
            EstimatedIrBrl: Math.Round(totalIr, 2),
            NetBalanceBrl: Math.Round(netBalance, 2),
            NetProfitBrl: Math.Round(netProfit, 2),
            NetProfitPct: Math.Round(netProfitPct, 2),
            TwrProfitabilityPct: twrProfitabilityPct);
    }

    public static FixedIncomeAccrualResult ComputeYieldMetricsFromBalances(
        double grossBalanceBrl,
        double principalBrl,
        DateOnly? earliestDepositDate,
        DateOnly asOfDate,
        string? ticker = null,
        string? name = null)
    {
        var grossBalance = Math.Max(0, grossBalanceBrl);
        var principal = Math.Max(0, principalBrl);
        var grossProfit = grossBalance - principal;
        var grossProfitPct = principal > 0 ? (grossProfit / principal) * 100.0 : 0.0;

        var isTaxExempt = IsTaxExemptFixedIncome(ticker, name);
        var holdingDays = earliestDepositDate.HasValue
            ? Math.Max(0, asOfDate.DayNumber - earliestDepositDate.Value.DayNumber)
            : 365;
        var irRatePct = grossProfit > 0 ? ResolveRegressiveIrRatePct(holdingDays, isTaxExempt) : 0.0;
        var irBrl = grossProfit > 0 ? grossProfit * (irRatePct / 100.0) : 0.0;
        var netBalance = Math.Max(0, grossBalance - irBrl);
        var netProfit = netBalance - principal;
        var netProfitPct = principal > 0 ? (netProfit / principal) * 100.0 : 0.0;

        return new FixedIncomeAccrualResult(
            GrossBalanceBrl: Math.Round(grossBalance, 2),
            RemainingPrincipalBrl: Math.Round(principal, 2),
            GrossProfitBrl: Math.Round(grossProfit, 2),
            GrossProfitPct: Math.Round(grossProfitPct, 2),
            EstimatedIrRatePct: Math.Round(irRatePct, 2),
            EstimatedIrBrl: Math.Round(irBrl, 2),
            NetBalanceBrl: Math.Round(netBalance, 2),
            NetProfitBrl: Math.Round(netProfit, 2),
            NetProfitPct: Math.Round(netProfitPct, 2),
            TwrProfitabilityPct: Math.Round(grossProfitPct, 2));
    }

    public static Dictionary<string, double> ComputeCumulativeCdiPctByMonth(
        DateOnly firstDate,
        DateOnly endDate,
        IReadOnlyDictionary<DateOnly, double>? historicalDailyCdiPct,
        double fallbackCdiAnnualPct = DefaultCdiAnnualPct)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (endDate < firstDate) return result;

        List<DateOnly>? sortedDates = historicalDailyCdiPct is { Count: > 0 }
            ? historicalDailyCdiPct.Keys.OrderBy(d => d).ToList()
            : null;
        var fallbackRate = Math.Max(0, fallbackCdiAnnualPct) / 100.0;

        var cursor = new DateOnly(firstDate.Year, firstDate.Month, 1);
        var endMonth = new DateOnly(endDate.Year, endDate.Month, 1);
        var prevEnd = firstDate;
        var quota = 1.0;

        while (cursor <= endMonth)
        {
            var lastDayOfMonth = new DateOnly(cursor.Year, cursor.Month, DateTime.DaysInMonth(cursor.Year, cursor.Month));
            var periodEnd = lastDayOfMonth > endDate ? endDate : lastDayOfMonth;
            if (periodEnd > prevEnd)
            {
                var factor = ComputeCompoundFactor(
                    prevEnd,
                    periodEnd,
                    "pct_cdi",
                    100.0,
                    fallbackRate,
                    DefaultIpcaAnnualPct,
                    sortedDates,
                    historicalDailyCdiPct,
                    null);
                quota *= factor;
                prevEnd = periodEnd;
            }

            result[$"{cursor.Year:D4}-{cursor.Month:D2}"] = Math.Round((quota - 1.0) * 100.0, 2);
            cursor = cursor.AddMonths(1);
        }

        return result;
    }

    private static double ComputeCompoundFactor(
        DateOnly start,
        DateOnly end,
        string curveType,
        double rateValue,
        double fallbackAnnualRate,
        double fallbackIpcaAnnualPct,
        List<DateOnly>? sortedBcbDates,
        IReadOnlyDictionary<DateOnly, double>? historicalDailyCdiPct,
        IReadOnlyDictionary<(int Year, int Month), double>? historicalMonthlyIpcaPct)
    {
        if (end <= start) return 1.0;

        if (sortedBcbDates is null || sortedBcbDates.Count == 0 || historicalDailyCdiPct is null)
        {
            var du = CountBusinessDays(start, end);
            return du > 0 ? Math.Pow(1.0 + fallbackAnnualRate, du / 252.0) : 1.0;
        }

        // Find first BCB date strictly greater than start using binary search
        var idx = sortedBcbDates.BinarySearch(start);
        idx = idx >= 0 ? idx + 1 : ~idx;

        var firstAvailable = sortedBcbDates[0];
        var lastAvailable = sortedBcbDates[^1];
        var factor = 1.0;

        // If start precedes earliest BCB series point, accrue strictly before firstAvailable
        var preCutoff = firstAvailable.AddDays(-1);
        if (start < preCutoff)
        {
            var preEnd = end < preCutoff ? end : preCutoff;
            var preDu = CountBusinessDays(start, preEnd);
            if (preDu > 0)
            {
                factor *= Math.Pow(1.0 + fallbackAnnualRate, preDu / 252.0);
            }
        }

        var dailySpreadFactor = curveType is "cdi_plus" or "ipca_plus" or "prefixado"
            ? Math.Pow(1.0 + rateValue / 100.0, 1.0 / 252.0)
            : 1.0;
        var fallbackDailyIpcaFactor = Math.Pow(1.0 + Math.Max(0, fallbackIpcaAnnualPct) / 100.0, 1.0 / 252.0);

        while (idx < sortedBcbDates.Count && sortedBcbDates[idx] <= end)
        {
            var bcbDate = sortedBcbDates[idx];
            var dailyCdiPct = historicalDailyCdiPct[bcbDate];

            factor *= curveType switch
            {
                "pct_cdi" => 1.0 + (dailyCdiPct / 100.0) * (rateValue / 100.0),
                "cdi_plus" => (1.0 + dailyCdiPct / 100.0) * dailySpreadFactor,
                "prefixado" => dailySpreadFactor,
                "ipca_plus" => ResolveDailyIpcaFactor(bcbDate, historicalMonthlyIpcaPct, fallbackDailyIpcaFactor) * dailySpreadFactor,
                _ => 1.0 + (dailyCdiPct / 100.0) * (rateValue > 0 ? rateValue / 100.0 : 1.0)
            };

            idx++;
        }

        // If end is after the latest published BCB date (e.g., today intraday), accrue tail with fallback rate
        if (end > lastAvailable)
        {
            var tailStart = start > lastAvailable ? start : lastAvailable;
            var tailDu = CountBusinessDays(tailStart, end);
            if (tailDu > 0)
            {
                factor *= Math.Pow(1.0 + fallbackAnnualRate, tailDu / 252.0);
            }
        }

        return factor;
    }

    private static double ResolveDailyIpcaFactor(
        DateOnly date,
        IReadOnlyDictionary<(int Year, int Month), double>? monthlyIpcaPct,
        double fallbackDailyFactor)
    {
        if (monthlyIpcaPct is not null && monthlyIpcaPct.TryGetValue((date.Year, date.Month), out var monthPct))
        {
            return Math.Pow(1.0 + monthPct / 100.0, 1.0 / 21.0);
        }
        return fallbackDailyFactor;
    }

    private static void ApplyFifoWithdrawal(List<DepositLot> lots, double withdrawAmount)
    {
        var remaining = withdrawAmount;
        var i = 0;
        while (i < lots.Count && remaining > 0.0001)
        {
            var lot = lots[i];
            if (lot.AccruedBrl <= remaining + 0.0001)
            {
                remaining -= lot.AccruedBrl;
                lots.RemoveAt(i);
            }
            else
            {
                var remainingRatio = (lot.AccruedBrl - remaining) / lot.AccruedBrl;
                lot.AccruedBrl -= remaining;
                lot.PrincipalBrl *= remainingRatio;
                remaining = 0;
            }
        }
    }

    private static bool TryParseRate(string raw, out double value) =>
        double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0;

    private sealed class DepositLot(DateOnly depositDate, double principalBrl, double accruedBrl)
    {
        public DateOnly DepositDate { get; } = depositDate;
        public double PrincipalBrl { get; set; } = principalBrl;
        public double AccruedBrl { get; set; } = accruedBrl;
    }
}
