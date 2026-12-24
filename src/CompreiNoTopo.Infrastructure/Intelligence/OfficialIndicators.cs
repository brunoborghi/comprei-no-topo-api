using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed record Indicator(double? Value, string Unit, string Formula, string Status = "calculated");

public sealed record OfficialIndicators(string Ticker, string AssetClass, string Source, DateTimeOffset CollectedAt)
{
    public string? Name { get; set; }
    public string? IssuerId { get; set; }
    public DateOnly? Period { get; set; }
    public DateOnly? Published { get; set; }
    public string? Filing { get; set; }
    public string? LatestDisclosure { get; set; }
    public DateOnly? LatestDisclosureDate { get; set; }
    public string? LatestForm { get; set; }
    public DateOnly? PriceDate { get; set; }
    public Dictionary<string, Indicator> Metrics { get; init; } = [];
    public List<string> Issues { get; init; } = [];
    public const string CurrentMethod = "official.v3";
    public string Method { get; init; } = CurrentMethod;

    public void Add(string key, double? value, string unit, string formula, string status = "calculated")
    {
        if (value is double n && double.IsFinite(n))
            Metrics[key] = new(Math.Round(n, 8), unit, formula, status);
    }

    public OfficialIndicators Filter(string? disabled)
    {
        var blocked = (disabled ?? "").Split(',', StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (blocked.Contains("dy12m")) blocked.UnionWith(["dividendYieldPct","paidYieldPct"]);
        return this with { Metrics = Metrics.Where(x => !blocked.Contains(x.Key)).ToDictionary() };
    }

    public void Distributions(IEnumerable<ServerCorporateEvent> events, DateOnly date, double price,
        CashObservation[]? reference = null)
    {
        if (price <= 0) return;
        var rows = events.Where(e => e.Source == "b3" && e.Ticker == Ticker && e.Currency == "BRL" &&
            e.Kind is "dividend" or "jcp" && e.AmountPerShare > 0 &&
            (AssetClass == "FIIs" || e.Label != "Rendimento")).DistinctBy(e => e.Id).ToArray();
        var start = date.AddYears(-1);
        bool InWindow(DateOnly? day) => day > start && day <= date;
        if (rows.Length == 0)
        {
            Issues.Add("no_b3_events");
            if (reference is not {Length:>0} || !reference.Any(x=>x.Payment<=start) ||
                reference.Any(x=>x.Payment<x.Record || x.Gross<=0 || !double.IsFinite(x.Gross))) return;
            var historyRows = reference.Distinct().ToArray();
            // Some pages display gross and net JCP for the same entitlement.
            if (historyRows.Any(a=>a.Jcp && (InWindow(a.Record)||InWindow(a.Payment)) &&
                historyRows.Any(b=>b.Jcp && b.Record==a.Record && b.Payment==a.Payment &&
                    b.Gross>a.Gross && Math.Abs(a.Gross-.85*b.Gross)<.000001)))
            { Issues.Add("ambiguous_jcp"); return; }
            if (historyRows.Any(x=>InWindow(x.Record)))
                Add("dividendYieldPct",100*historyRows.Where(x=>InWindow(x.Record)).Sum(x=>x.Gross)/price,
                "%","Investidor10 by record date / B3 close, 12m","provisional");
            if (historyRows.Any(x=>InWindow(x.Payment)))
                Add("paidYieldPct",100*historyRows.Where(x=>InWindow(x.Payment)).Sum(x=>x.Gross)/price,
                "%","Investidor10 by payment date / B3 close, 12m","provisional");
            if (Metrics.ContainsKey("dividendYieldPct") || Metrics.ContainsKey("paidYieldPct"))
                Issues.Add("provisional_cash_history");
            return;
        }
        var earned = rows.Where(e => InWindow(e.RecordDate)).ToArray();
        var paid = rows.Where(e => DateOnly.TryParse(e.PaymentDate, out var pay) && InWindow(pay)).ToArray();
        // A short supplement needs independent corroboration of the complete window.
        var history = reference ?? [];
        bool Match(CashObservation other, ServerCorporateEvent ev) => other.Record == ev.RecordDate &&
            other.Payment.ToString("yyyy-MM-dd") == ev.PaymentDate && other.Jcp == (ev.Kind == "jcp") &&
            Math.Abs(other.Gross - ev.AmountPerShare!.Value) < 0.000001;
        var referenceEarned = history.Where(x=>InWindow(x.Record)).ToArray();
        bool corroborated = history.Any(x=>x.Record<=start) && referenceEarned.Length == earned.Length &&
            referenceEarned.All(x=>earned.Any(e=>Match(x,e))) && earned.All(e=>referenceEarned.Any(x=>Match(x,e)));
        if ((rows.Any(e => e.RecordDate <= start) || corroborated) && earned.Length > 0)
            Add("dividendYieldPct", 100 * earned.Sum(e => e.AmountPerShare) / price, "%",
                "B3 gross dividend + JCP by record date / close, 12m");
        else Issues.Add("incomplete_record_window");
        if (rows.Any(e => DateOnly.TryParse(e.PaymentDate, out var pay) && pay <= start) && paid.Length > 0)
            Add("paidYieldPct", 100 * paid.Sum(e => e.AmountPerShare) / price, "%",
                "B3 gross dividend + JCP by payment date / close, 12m");
        else if (corroborated && paid.Length > 0 && history.Any(x=>x.Payment<=start) &&
            paid.All(e=>history.Any(x=>Match(x,e))))
        {
            var earlier = history.Where(x=>x.Record<=start && InWindow(x.Payment) && !paid.Any(e=>Match(x,e))).ToArray();
            Add("paidYieldPct",100*(paid.Sum(e=>e.AmountPerShare)+earlier.Sum(x=>x.Gross))/price,"%",
                "B3 gross payments + Investidor10 prior rights / close, 12m","cross_checked");
        }
        else Issues.Add("incomplete_payment_window");
    }

    public bool VerifiedException(string key) => Metrics.ContainsKey(key) && key switch
    {
        "pl" or "lpa" or "roePct" => Metrics.GetValueOrDefault("netIncome")?.Status=="cross_checked",
        "vacancyPct" => Metrics[key].Status=="reviewed",
        _ => false
    };

    public static bool Restricted(string ticker, string field) => (ticker, field) switch
    {
        ("KLBN11" or "KLBN4", "pl" or "lpa" or "roePct") => true,
        ("ITSA4" or "BBAS3" or "BBSE3" or "ROXO34", "evEbitda" or "roicPct") => true,
        ("B3SA3","roicPct") => true,
        ("BTLG11","vacancyPct") => true,
        _ => false
    };
}

public sealed record Accounts(string Name, string Cnpj, DateOnly End, DateOnly Filed, string Document,
    double? Income, double? Equity, double? OpeningEquity, double? Shares, double? Revenue,
    double? Ebit, double? Depreciation, double? Capital, double? OpeningCapital, double? NetDebt,
    double? Minority, double? Common, double? Preferred)
{
    public bool ReconciledIncome { get; init; }
    public void Apply(OfficialIndicators report, IReadOnlyDictionary<string,double> prices)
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
        if (OfficialIndicators.Restricted(ticker,"evEbitda"))
        {
            report.Issues.Add("industrial_metrics_not_applicable");
            return;
        }
        report.Add("ebit", Ebit, "BRL", "CVM DRE 3.05 TTM");
        report.Add("ebitda", Ebit + Depreciation, "BRL", "EBIT + abs(DVA 7.04.01 TTM)", "provisional");
        if (!OfficialIndicators.Restricted(ticker,"roicPct") && Capital > 0 && OpeningCapital > 0)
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
        return end == new DateOnly(2026,9,30) && total == verified ? 1000 : null;
    }
}
