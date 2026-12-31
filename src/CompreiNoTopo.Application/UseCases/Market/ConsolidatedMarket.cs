namespace CompreiNoTopo.Application.UseCases.Market;

public sealed record MarketReading(string Source, DateTimeOffset CollectedAt, FundamentusRow Values,
    string? Name = null, string? Cnpj = null, string? LegalName = null, CashObservation[]? Cash = null,
    double? FirmValue = null);

public sealed record CashObservation(DateOnly Record, DateOnly Payment, double Gross, bool Jcp);

public sealed record IndicatorCheck(string Selected, string Status, Dictionary<string, double> Values);
public sealed record ConsolidatedMarket(string AssetClass, DateTimeOffset CollectedAt, FundamentusRow Data,
    string? Name, string? Cnpj, string? LegalName, string IdentityStatus,
    Dictionary<string, IndicatorCheck> Checks, MarketReading[] Sources, string[] Unavailable)
{
    /// The provider whose value goes out before the own calculation.
    public const string Provider = "brapi";

    public OfficialIndicators? Official { get; init; }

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
        var usable = official != null && official.Ticker == ticker && official.AssetClass == AssetClass &&
            official.CollectedAt.AddDays(1) > now && IdentityStatus != "conflict" &&
            (Cnpj == null || official.IssuerId == Cnpj);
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
            Cnpj = usable ? official!.IssuerId ?? Cnpj : Cnpj,
            CollectedAt = usable && official!.CollectedAt > CollectedAt ? official.CollectedAt : CollectedAt
        };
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
