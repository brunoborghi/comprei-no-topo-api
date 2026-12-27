using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed record Accounts(string Name, string Cnpj, DateOnly End, DateOnly Filed, string Document,
    double? Income, double? Equity, double? OpeningEquity, double? Shares, double? Revenue,
    double? Ebit, double? Depreciation, double? Capital, double? OpeningCapital, double? NetDebt,
    double? Minority, double? Common, double? Preferred)
{
    public bool ReconciledIncome { get; init; }
    public void Apply(OfficialIndicators report, IReadOnlyDictionary<string, double> prices)
    {
        report.Name = Name;
        report.IssuerId = Cnpj;
        report.Period = End;
        report.Published = Filed;
        report.Filing = Document;
        var ticker = report.Ticker;
        double? price = prices.TryGetValue(ticker, out var p) && p > 0 ? p : null;
        var factor = ticker == "KLBN11" ? 5 : ticker.EndsWith("11") ? (int?)null : 1;
        var scale = ShareScale(Cnpj, End, Shares);
        if (scale == 1000) report.Issues.Add("shares_reported_in_thousands");
        if (scale == null) report.Issues.Add("share_scale_unverified");
        var units = Shares > 0 && factor > 0 ? Shares * scale / factor : null;
        report.Add("netIncome", Income, "BRL", ReconciledIncome ?
            "CVM TTM parent income, individual DRE 3.11 checked against DMPL 5.05.01 where split unavailable" :
            "CVM DRE 3.11.01 TTM", ReconciledIncome ? "cross_checked" : "calculated");
        report.Add("equity", Equity, "BRL", "CVM equity attributable to parent");
        report.Add("revenue", Revenue, "BRL", "CVM DRE 3.01 TTM");
        report.Add("vpa", Equity / units, "BRL", "equity / units");
        if (Equity > 0) report.Add("pvp", price * units / Equity, "x", "close / book per unit");
        if (ReconciledIncome || !OfficialIndicators.Restricted(ticker, "pl"))
        {
            report.Add("lpa", Income / units, "BRL", "TTM parent income / end units");
            if (Income != 0) report.Add("pl", price * units / Income, "x", "close / TTM earnings per unit");
            if (OpeningEquity > 0 && Equity > 0)
                report.Add("roePct", 200 * Income / (OpeningEquity + Equity), "%", "TTM parent income / mean parent equity");
        }
        else report.Issues.Add("earnings_manual_review");
        if (OfficialIndicators.Restricted(ticker, "evEbitda"))
        {
            report.Issues.Add("industrial_metrics_not_applicable");
            return;
        }
        report.Add("ebit", Ebit, "BRL", "CVM DRE 3.05 TTM");
        report.Add("ebitda", Ebit + Depreciation, "BRL", "EBIT + abs(DVA 7.04.01 TTM)", "provisional");
        if (!OfficialIndicators.Restricted(ticker, "roicPct") && Capital > 0 && OpeningCapital > 0)
        {
            report.Add("openingCapital", OpeningCapital, "BRL", "consolidated equity + net debt, t-12m");
            report.Add("capital", Capital, "BRL", "consolidated equity + net debt");
            report.Add("roicPct", 132 * Ebit / (Capital + OpeningCapital), "%", "EBIT * 0.66 / mean capital", "model");
        }
        else report.Issues.Add("roic_unavailable");
        // Units do not represent additional issued capital. Never price two preferred classes with one quote.
        var root = ticker[..4];
        double? ClassValue(double? shares, string suffix) => shares == 0 ? 0 :
            prices.TryGetValue(root + suffix, out var close) ? shares * close : null;
        var marketCap = (ClassValue(Common, "3") + ClassValue(Preferred, "4")) * scale;
        if (ticker == "UNIP6" || ticker == "UNIP5") marketCap = null;
        var ev = marketCap + NetDebt + Minority;
        report.Add("enterpriseValue", ev, "BRL", "ON + PN market cap + net debt + noncontrolling interests", "provisional");
        if (Ebit + Depreciation > 0)
            report.Add("evEbitda", ev / (Ebit + Depreciation), "x", "enterprise value / TTM EBITDA", "provisional");
        if (!report.Metrics.ContainsKey("evEbitda")) report.Issues.Add("ev_inputs_incomplete");
    }

    // CVM composição do capital has no scale column. Pin exceptions to verified
    // ITR totals. Withhold ambiguous revisions until their units are confirmed.
    internal static double? ShareScale(string id, DateOnly end, double? total)
    {
        var verified = id switch
        {
            "28.594.234/0001-23" => 1050378,
            "61.532.644/0001-15" => 11213687,
            "33.592.510/0001-54" => 4255762,
            _ => 0
        };
        if (verified == 0 || total >= verified * 500d) return 1;
        return end == new DateOnly(2026, 9, 30) && total == verified ? 1000 : null;
    }
}
