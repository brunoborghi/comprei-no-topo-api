using System.Text.Json.Serialization;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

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
    /// How each indicator of brapi compares with the own calculation. Only in the list of the portfolio: the stored report has none.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, IndicatorCheck>? Checks { get; init; }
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
        if (blocked.Contains("dy12m")) blocked.UnionWith(["dividendYieldPct", "paidYieldPct"]);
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
            if (reference is not { Length: > 0 } || !reference.Any(x => x.Payment <= start) ||
                reference.Any(x => x.Payment < x.Record || x.Gross <= 0 || !double.IsFinite(x.Gross))) return;
            var historyRows = reference.Distinct().ToArray();
            // Some pages display gross and net JCP for the same entitlement.
            if (historyRows.Any(a => a.Jcp && (InWindow(a.Record) || InWindow(a.Payment)) &&
                historyRows.Any(b => b.Jcp && b.Record == a.Record && b.Payment == a.Payment &&
                    b.Gross > a.Gross && Math.Abs(a.Gross - .85 * b.Gross) < .000001)))
            { Issues.Add("ambiguous_jcp"); return; }
            if (historyRows.Any(x => InWindow(x.Record)))
                Add("dividendYieldPct", 100 * historyRows.Where(x => InWindow(x.Record)).Sum(x => x.Gross) / price,
                "%", "Investidor10 by record date / B3 close, 12m", "provisional");
            if (historyRows.Any(x => InWindow(x.Payment)))
                Add("paidYieldPct", 100 * historyRows.Where(x => InWindow(x.Payment)).Sum(x => x.Gross) / price,
                "%", "Investidor10 by payment date / B3 close, 12m", "provisional");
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
        var referenceEarned = history.Where(x => InWindow(x.Record)).ToArray();
        bool corroborated = history.Any(x => x.Record <= start) && referenceEarned.Length == earned.Length &&
            referenceEarned.All(x => earned.Any(e => Match(x, e))) && earned.All(e => referenceEarned.Any(x => Match(x, e)));
        if ((rows.Any(e => e.RecordDate <= start) || corroborated) && earned.Length > 0)
            Add("dividendYieldPct", 100 * earned.Sum(e => e.AmountPerShare) / price, "%",
                "B3 gross dividend + JCP by record date / close, 12m");
        else Issues.Add("incomplete_record_window");
        if (rows.Any(e => DateOnly.TryParse(e.PaymentDate, out var pay) && pay <= start) && paid.Length > 0)
            Add("paidYieldPct", 100 * paid.Sum(e => e.AmountPerShare) / price, "%",
                "B3 gross dividend + JCP by payment date / close, 12m");
        else if (corroborated && paid.Length > 0 && history.Any(x => x.Payment <= start) &&
            paid.All(e => history.Any(x => Match(x, e))))
        {
            var earlier = history.Where(x => x.Record <= start && InWindow(x.Payment) && !paid.Any(e => Match(x, e))).ToArray();
            Add("paidYieldPct", 100 * (paid.Sum(e => e.AmountPerShare) + earlier.Sum(x => x.Gross)) / price, "%",
                "B3 gross payments + Investidor10 prior rights / close, 12m", "cross_checked");
        }
        else Issues.Add("incomplete_payment_window");
    }

    public bool VerifiedException(string key) => Metrics.ContainsKey(key) && key switch
    {
        "pl" or "lpa" or "roePct" => Metrics.GetValueOrDefault("netIncome")?.Status == "cross_checked",
        "vacancyPct" => Metrics[key].Status == "reviewed",
        _ => false
    };

    public static bool Restricted(string ticker, string field) => (ticker, field) switch
    {
        ("KLBN11" or "KLBN4", "pl" or "lpa" or "roePct") => true,
        ("ITSA4" or "BBAS3" or "BBSE3" or "ROXO34", "evEbitda" or "roicPct") => true,
        ("B3SA3", "roicPct") => true,
        ("BTLG11", "vacancyPct") => true,
        _ => false
    };
}
