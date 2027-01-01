using System.Globalization;
using System.Text.Json.Serialization;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed record MarketReading(string Source, DateTimeOffset CollectedAt, FundamentusRow Values,
    string? Name = null, string? Cnpj = null, string? LegalName = null, CashObservation[]? Cash = null,
    double? FirmValue = null);

public sealed record CashObservation(DateOnly Record, DateOnly Payment, double Gross, bool Jcp);

public sealed record IndicatorCheck(string Selected, string Status, Dictionary<string, double> Values);

/// Where an indicator completed by another reading came from. ReferenceDate is of the number, and CollectedAt of the reading.
/// Stale comes only when that reading is over a day old.
public sealed record IndicatorOrigin(string Source, string? ReferenceDate, DateTimeOffset CollectedAt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Stale { get; init; }
}

public sealed record ConsolidatedMarket(string AssetClass, DateTimeOffset CollectedAt, FundamentusRow Data,
    string? Name, string? Cnpj, string? LegalName, string IdentityStatus,
    Dictionary<string, IndicatorCheck> Checks, MarketReading[] Sources, string[] Unavailable)
{
    /// The provider whose value goes out before the own calculation.
    public const string Provider = "brapi";

    /// Why nothing of the provider is here, next to its name in Unavailable.
    public const string NotCollected = "brapi_not_collected", NotListed = "brapi_not_listed";
    /// The collection of the provider is over a day old. What the own calculation could not replace may have left.
    public const string Old = "brapi_stale";

    public OfficialIndicators? Official { get; init; }

    public FinancialVacancy? FinancialVacancy { get; init; }

    /// Only when the yield came from the reading of the fund, or is an old one of the provider.
    public IndicatorOrigin? DividendYieldOrigin { get; init; }

    /// The yield of a fund from its own reading, when nothing else has it or when the one of the provider is over a day old.
    /// Without that reading the old one stays and says so. One that is withheld or turned off stays as it is.
    public static ConsolidatedMarket WithFundYield(ConsolidatedMarket item, string ticker, FiiReading? fund, string? disabled, DateTimeOffset now)
    {
        const string key = "dividendYieldPct";
        if (OfficialIndicators.Restricted(ticker, key)) return item;
        var provided = item.Sources.FirstOrDefault(s => s.Source == Provider);
        // The own calculation is of the day: where it took the place of the provider there is nothing old.
        var old = item.OldYield ? provided?.Values.DividendYieldPct : null;
        if (item.Data.DividendYieldPct != null && old == null) return item;
        ConsolidatedMarket With(double value, string? day, DateTimeOffset at) => item with
        {
            Data = item.Data with { DividendYieldPct = value },
            Checks = new(item.Checks) { [key] = new(Provider, "single", new() { [Provider] = value }) },
            DividendYieldOrigin = new(Provider, day, at) { Stale = at.AddDays(1) <= now ? true : null }
        };
        if (fund != null && Of(fund, ticker, disabled).DividendYieldPct is double value && !(Digits(item.Cnpj) is { } known && Digits(fund.Cnpj) is { } other && known != other) &&
            (old == null || Instant(fund) > provided!.CollectedAt))
            return With(value, fund.Indicators!.AsOfDate, Instant(fund));
        return old is double kept ? With(kept, null, provided!.CollectedAt) : item;
    }

    /// True when the yield of the provider is over a day old and no own calculation took its place.
    public bool OldYield => Unavailable.Contains(Old) && (Checks.GetValueOrDefault("dividendYieldPct")?.Selected is null or Provider);

    /// A fund that is neither in the collection nor in the own calculations, as its own reading has it. Null when that has no indicator.
    public static ConsolidatedMarket? OfFund(string ticker, FiiReading? fund, string? disabled, string missing, DateTimeOffset now)
    {
        if (fund == null) return null;
        var values = Of(fund, ticker, disabled);
        if (values is { DividendYieldPct: null, Pvp: null, Vpa: null, VacancyPct: null }) return null;
        var item = Merge("FIIs", [new(Provider, Instant(fund), values, fund.Name, fund.Cnpj)], [Provider, missing], now, disabled);
        return values.DividendYieldPct == null ? item : item with
        {
            DividendYieldOrigin = new(Provider, fund.Indicators!.AsOfDate, Instant(fund)) { Stale = Instant(fund).AddDays(1) <= now ? true : null }
        };
    }

    private static FundamentusRow Of(FiiReading fund, string ticker, string? disabled) =>
        new FundamentusRow(null, fund.Indicators?.Pvp, null, fund.Indicators?.DividendYield12mPct, null, null, null, fund.Vacancy?.VacancyPct,
            Vpa: fund.Indicators?.NavPerShare).Filter(disabled).Withhold(ticker);

    private static DateTimeOffset Instant(FiiReading fund) => DateTimeOffset.Parse(fund.FetchedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    /// The sources write a CNPJ with and without its marks.
    public static string? Digits(string? cnpj) => cnpj == null ? null : string.Concat(cnpj.Where(char.IsAsciiDigit));

    /// Where the values that go out came from, the provider first.
    public string Origin
    {
        get
        {
            var chosen = Checks.Values.Select(x => x.Selected).Where(x => x != "withheld").Distinct()
                .OrderBy(x => x != Provider).ToArray();
            return chosen.Contains(Provider) ? string.Join("+", chosen) : Official?.Source ?? string.Join("+", Sources.Select(x => x.Source));
        }
    }

    public ConsolidatedMarket Prefer(string ticker, OfficialIndicators? official, DateTimeOffset now)
    {
        var own = official != null && official.Ticker == ticker && official.AssetClass == AssetClass;
        // The provider names another company for a share. The report was reconciled with CVM, so its company stays.
        var overruled = own && AssetClass == "Ações BR" && Cnpj != null && official!.IssuerId != null && official.IssuerId != Cnpj &&
            Sources.Length > 0 && Sources.All(x => x.Source == Provider);
        var usable = own && official!.CollectedAt.AddDays(1) > now && IdentityStatus != "conflict" &&
            (Cnpj == null || official.IssuerId == Cnpj || overruled);
        var checks = new Dictionary<string, IndicatorCheck>(Checks);
        double? Select(string key, double? alternate)
        {
            checks.TryGetValue(key, out var check);
            if (OfficialIndicators.Restricted(ticker, key) && !(usable && official!.VerifiedException(key)))
            {
                if (check != null) checks[key] = check with { Selected = "withheld" };
                return null;
            }
            if (!usable || !official!.Metrics.TryGetValue(key, out var metric) || metric.Value is not double chosen)
            {
                if (!usable || CollectedAt.AddDays(1) > now) return alternate;
                if (check?.Selected == Provider) checks.Remove(key);
                return null;
            }
            var values = new Dictionary<string, double>(check?.Values ?? []) { [official.Source] = chosen };
            // The own calculation only checks the provider. It takes the place of a value that is absent or a day old.
            if (check?.Selected == Provider && alternate is double first && CollectedAt.AddDays(1) > now &&
                !OfficialIndicators.Restricted(ticker, key))
            {
                checks[key] = new(Provider, IndicatorDifference.Percent(first, chosen) <= IndicatorDifference.LimitPct
                    ? "consistent" : "divergent", values);
                return first;
            }
            var tolerance = key.EndsWith("Pct") ? .5 : Math.Max(.01, values.Values.Max(Math.Abs) * .05);
            checks[key] = new(official.Source, values.Count == 1 ? "single" :
                values.Values.Max() - values.Values.Min() <= tolerance ? "consistent" : "divergent", values);
            return chosen;
        }
        var data = Data with
        {
            Pl = Select("pl", Data.Pl),
            Pvp = Select("pvp", Data.Pvp),
            Lpa = Select("lpa", Data.Lpa),
            Vpa = Select("vpa", Data.Vpa),
            RoePct = Select("roePct", Data.RoePct),
            DividendYieldPct = Select("dividendYieldPct", Data.DividendYieldPct),
            EvEbitda = Select("evEbitda", Data.EvEbitda),
            RoicPct = Select("roicPct", Data.RoicPct),
            VacancyPct = Select("vacancyPct", Data.VacancyPct)
        };
        return this with
        {
            Data = data,
            Checks = checks,
            Official = usable ? official : null,
            LegalName = usable ? official!.Name ?? LegalName : LegalName,
            Cnpj = usable || overruled ? official!.IssuerId ?? Cnpj : Cnpj,
            IdentityStatus = overruled ? "conflict" : IdentityStatus,
            CollectedAt = usable && official!.CollectedAt > CollectedAt ? official.CollectedAt : CollectedAt
        };
    }

    private static readonly (string Key, string Unit, Func<FundamentusRow, double?> Get)[] Served =
    [
        ("pl", "x", x => x.Pl), ("pvp", "x", x => x.Pvp), ("lpa", "BRL", x => x.Lpa), ("vpa", "BRL", x => x.Vpa), ("roePct", "%", x => x.RoePct),
        ("dividendYieldPct", "%", x => x.DividendYieldPct), ("evEbitda", "x", x => x.EvEbitda), ("roicPct", "%", x => x.RoicPct),
        ("vacancyPct", "%", x => x.VacancyPct)
    ];

    /// The row of the portfolio: what goes out here takes the place of the same indicators of the own report.
    public OfficialIndicators Position(string ticker, OfficialIndicators? own)
    {
        var row = own ?? new OfficialIndicators(ticker, AssetClass, "", CollectedAt) { Name = Name };
        var metrics = new Dictionary<string, Indicator>(row.Metrics);
        foreach (var (key, unit, get) in Served)
            if (get(Data) is not double value) metrics.Remove(key);
            else if (Checks.GetValueOrDefault(key)?.Selected == Provider) metrics[key] = new(value, unit, Provider, "reported");
        var provided = own == null || Checks.Values.Any(x => x.Selected == Provider);
        return Explained(row with
        {
            Source = own == null ? Provider : provided ? Provider + "+" + own.Source : own.Source,
            IssuerId = Cnpj ?? row.IssuerId,
            Metrics = metrics,
            Checks = Checks
        });
    }

    /// Says that a yield or a firm multiple has no source. One that is withheld is not missing.
    public static OfficialIndicators Explained(OfficialIndicators row)
    {
        bool Absent(string key) => !row.Metrics.ContainsKey(key) && !OfficialIndicators.Restricted(row.Ticker, key);
        List<string> issues = [.. row.Issues];
        if (Absent("dividendYieldPct")) issues.Add("dividend_yield_unavailable");
        if (row.AssetClass == "Ações BR" && Absent("evEbitda")) issues.Add("ev_ebitda_unavailable");
        return row with { Issues = issues, Checks = row.Checks ?? [] };
    }

    public static ConsolidatedMarket Merge(string category, MarketReading[] readings, string[] unavailable,
        DateTimeOffset now, string? disabled)
    {
        var fresh = readings.Where(x => x.CollectedAt.AddDays(1) > now).ToArray();
        var active = (fresh.Length > 0 ? fresh : readings.OrderByDescending(x => x.CollectedAt).Take(1))
            .Select(x => x with { Values = x.Values.Filter(disabled) }).ToArray();
        var ids = active.Select(x => x.Cnpj).OfType<string>().Distinct().ToArray();
        var conflict = ids.Length > 1;
        var checks = new Dictionary<string, IndicatorCheck>();
        double? Pick(string key, Func<FundamentusRow, double?> get, bool pct = false)
        {
            var values = active.Where(x => get(x.Values).HasValue)
                .ToDictionary(x => x.Source, x => get(x.Values)!.Value);
            if (values.Count == 0) return null;
            var first = values.First();
            var tolerance = pct ? 0.5 : Math.Max(0.01, values.Values.Max(Math.Abs) * .05);
            var status = values.Count == 1 ? "single" :
                values.Values.Max() - values.Values.Min() <= tolerance ? "consistent" : "divergent";
            checks[key] = new(first.Key, status, values);
            return conflict && first.Key != "fundamentus" ? null : first.Value;
        }
        var data = new FundamentusRow(Pick("pl", x => x.Pl), Pick("pvp", x => x.Pvp),
            Pick("roePct", x => x.RoePct, true), Pick("dividendYieldPct", x => x.DividendYieldPct, true),
            Pick("evEbitda", x => x.EvEbitda), Pick("roicPct", x => x.RoicPct, true),
            Pick("ffoYieldPct", x => x.FfoYieldPct, true), Pick("vacancyPct", x => x.VacancyPct, true),
            Pick("lpa", x => x.Lpa), Pick("vpa", x => x.Vpa));
        return new(category, active.Min(x => x.CollectedAt), data,
            conflict ? null : active.Select(x => x.Name).OfType<string>().FirstOrDefault(),
            conflict ? null : ids.FirstOrDefault(),
            conflict ? null : active.Select(x => x.LegalName).OfType<string>().FirstOrDefault(),
            conflict ? "conflict" : ids.Length == 0 ? "missing" : active.Count(x => x.Cnpj != null) > 1 ? "consistent" : "single",
            checks, active, unavailable);
    }
}
