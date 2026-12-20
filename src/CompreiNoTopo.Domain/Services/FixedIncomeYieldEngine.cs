using System.Globalization;
using System.Text.RegularExpressions;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Domain.Services;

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
        if (orderedAssetTxs.Count == 0)
            return (0, 0);

        var annualRate = ResolveAnnualRate(curve, cdiAnnualPct, ipcaAnnualPct);
        var accrued = 0.0;
        var principal = 0.0;
        DateOnly? lastDate = null;

        foreach (var tx in orderedAssetTxs)
        {
            if (!DateOnly.TryParseExact(tx.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var txDate))
            {
                continue;
            }

            if (lastDate.HasValue && txDate > lastDate.Value && accrued > 0)
            {
                var du = CountBusinessDays(lastDate.Value, txDate);
                if (du > 0)
                {
                    accrued *= Math.Pow(1.0 + annualRate, du / 252.0);
                }
            }

            var amount = Math.Abs(tx.TotalBrl);
            if (tx.Type.Equals("Compra", StringComparison.OrdinalIgnoreCase) ||
                tx.Type.Equals("Aporte", StringComparison.OrdinalIgnoreCase))
            {
                accrued += amount;
                principal += amount;
            }
            else if (tx.Type.Equals("Venda", StringComparison.OrdinalIgnoreCase) ||
                     tx.Type.Equals("Retirada", StringComparison.OrdinalIgnoreCase))
            {
                if (accrued > 0 && amount > 0)
                {
                    var withdrawn = Math.Min(amount, accrued);
                    var remainingRatio = (accrued - withdrawn) / accrued;
                    accrued = Math.Max(0, accrued - withdrawn);
                    principal = accrued <= 0.01 ? 0 : principal * remainingRatio;
                }
            }

            lastDate = txDate;
        }

        if (lastDate.HasValue && asOfDate > lastDate.Value && accrued > 0)
        {
            var du = CountBusinessDays(lastDate.Value, asOfDate);
            if (du > 0)
            {
                accrued *= Math.Pow(1.0 + annualRate, du / 252.0);
            }
        }

        return (Math.Round(accrued, 2), Math.Round(principal, 2));
    }

    private static bool TryParseRate(string raw, out double value) =>
        double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0;
}
