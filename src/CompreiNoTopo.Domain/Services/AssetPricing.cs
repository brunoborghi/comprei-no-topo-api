using CompreiNoTopo.Domain.Entities;
using System.Globalization;

namespace CompreiNoTopo.Domain.Services;

public static class AssetPricing
{
    public static bool Valid(YieldCurveConfig c) => c.CurveType is "prefixado" or "pct_cdi" or "cdi_plus" or "ipca_plus"
        && double.IsFinite(c.RateValue) && c.RateValue is >= 0 and <= 10000;

    public static PricingRevision Capture(PortfolioAsset asset) =>
        new(asset.Pricing?.Version ?? 0, asset.Name, asset.YieldCurve, asset.ManualBalanceBrl,
            asset.Pricing is { } p ? p.ValueBrl : asset.BalanceBrl, asset.Pricing?.Method ?? "legacy",
            asset.Pricing?.AsOf ?? asset.UpdatedAt ?? "unknown", asset.Pricing?.Maturity, asset.CustomProductId);

    public static PortfolioAsset Evaluate(PortfolioAsset asset, PortfolioAsset? previous, List<PortfolioTransaction> txs,
        ConsolidationMarketContext? context, DateOnly day, bool missingCost, bool unmatchedWithdrawal = false, bool ptaxCost = false)
    {
        var prior = previous?.Pricing;
        var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // An official plan quote supersedes a typed balance and a contract curve.
        var unitized = PlanQuotes.Unitized(context, asset.Ticker);
        var planQuote = unitized ? PlanQuotes.Latest(context, asset.Ticker, day) : null;
        var manual = !unitized && asset.ManualBalanceBrl.HasValue && asset.AssetClass is "Previdência / Outros" or "Renda Fixa" or "Tesouro";
        var method = unitized ? "plan_quote" : manual ? "manual" : asset.AssetClass == "Tesouro" ? "redemption" :
            asset.AssetClass is "Renda Fixa" or "Previdência / Outros" ? "curve" : "last_quote";
        string? reason = null;
        string? estimatedAfter = null;
        var contracts = txs.Select(t => t.CustomProductId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Take(2).Count();
        if (manual && prior?.Method == "manual") date = prior.AsOf;
        // The date the holder set on the valuation wins over the contract's.
        var maturity = prior?.Maturity ?? (asset.AssetClass == "Renda Fixa" ? FixedIncomeYieldEngine.Contract(context?.Products,
            asset.OwnerId, asset.CustomProductId, asset.Ticker)?.Maturity : null);
        if (!manual && maturity is { } end && string.CompareOrdinal(date, end) >= 0) reason = "matured";
        else if (method == "curve")
        {
            if (asset.YieldCurve is not { } curve || !Valid(curve)) reason = "missing_curve";
            else if (curve.CurveType != "prefixado" && txs.Count > 0 && DateOnly.TryParseExact(txs[0].Date, "yyyy-MM-dd", out var first))
            {
                for (var d = first; d < day;)
                {
                    d = d.AddDays(1);
                    if (!FixedIncomeYieldEngine.IsBusinessDay(d)) continue;
                    if (curve.CurveType == "ipca_plus" ? context?.HistoricalMonthlyIpcaPct?.ContainsKey((d.Year, d.Month)) != true :
                        context?.HistoricalDailyCdiPct?.ContainsKey(d) != true)
                    {
                        // The curve engine already accrues the unpublished tail at the
                        // annual reference rate. Never bridge an internal gap this way.
                        if (curve.CurveType != "ipca_plus" &&
                            context?.HistoricalDailyCdiPct is { Count: > 0 } rates &&
                            rates.Keys.Max() is var published && published < d &&
                            day.DayNumber - published.DayNumber <= 7 && double.IsFinite(rates[published]))
                            estimatedAfter = published.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        else reason = "missing_rate";
                        break;
                    }
                }
            }
        }
        else if (unitized)
        {
            if (planQuote is not { } quote) reason = "missing_quote";
            else
            {
                date = quote.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                // Month M is published during M+1. Older than that is a carried value.
                if (quote.Day < new DateOnly(day.Year, day.Month, 1).AddMonths(-2)) estimatedAfter = date;
            }
        }
        else if (!manual && asset.CurrentPrice <= 0) reason = method == "redemption" ? "missing_pu" : "missing_price";
        else if (asset.Currency == "USD" && asset.FxRate <= 0) reason = "missing_fx";
        if (method == "last_quote" && asset.CurrentPrice > 0 && !(previous?.CurrentPrice > 0)) method = "monthly_close";
        if (method == "last_quote") date = prior?.AsOf ?? previous?.UpdatedAt ?? "unknown";
        if (method == "curve" && unmatchedWithdrawal) reason = "unmatched_withdrawal";
        if (contracts > 1 || method == "curve" && txs.Where(t => t.YieldCurve != null)
            .Select(t => (t.YieldCurve!.CurveType, t.YieldCurve.RateValue)).Distinct().Take(2).Count() > 1) reason = "contract_conflict";
        if (txs.Any(t => t.Type == "Conversão pendente")) reason = "conversion_pending";
        if (method == "curve" && reason == null && context?.BankMarks?.Any(m => m.Owner == asset.OwnerId &&
            m.Symbol == asset.Ticker && m.Day == day && m.Gross == asset.BalanceBrl && m.Net == asset.NetBalanceBrl) == true)
        {
            method = "bank_statement";
            estimatedAfter = null;
            // Gross minus net may also include IOF. Do not present it as IR.
            asset = asset with { EstimatedIrBrl = null, EstimatedIrRatePct = null };
        }
        var basis = new PricingBasis(method, date, reason == null ? asset.BalanceBrl : null, missingCost ? null : asset.InvestedBrl,
            reason ?? (missingCost ? "missing_cost_fx" : null), prior?.Version ?? 0, maturity, prior?.History ?? [],
            EstimatedAfter: reason == null ? estimatedAfter : null,
            // The cost in reais was converted by the official rate of each trade date.
            CostEstimate: ptaxCost && !missingCost ? "ptax" : null);
        if (reason != null) return asset with
        {
            Pricing = basis,
            CurrentPrice = 0,
            BalanceBrl = 0,
            BalanceNative = null,
            GrossProfitBrl = null,
            GrossProfitPct = null,
            FixedIncome = null,
            EstimatedIrBrl = null,
            EstimatedIrRatePct = null,
            NetBalanceBrl = null,
            NetProfitBrl = null,
            NetProfitPct = null,
            VariationPct = null,
            ProfitabilityPct = null,
            DailyChangePct = null,
            ProfitabilityMethod = "unavailable"
        };
        if (missingCost) return asset with { Pricing = basis, VariationPct = null, ProfitabilityPct = null, ProfitabilityMethod = "unavailable" };
        return asset with { Pricing = basis };
    }
}
