using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed record MarketReading(string Source, DateTimeOffset CollectedAt, FundamentusRow Values,
    string? Name = null, string? Cnpj = null, string? LegalName = null, CashObservation[]? Cash = null,
    double? FirmValue = null);

public sealed record CashObservation(DateOnly Record, DateOnly Payment, double Gross, bool Jcp);

public static class MarketPage
{
    private static bool ValidCnpj(string formatted)
    {
        var digits = formatted.Where(char.IsAsciiDigit).Select(c => c - '0').ToArray();
        if (digits.Length != 14 || digits.Distinct().Count() == 1) return false;
        for (var length = 12; length <= 13; length++)
        {
            var sum = 0;
            for (var i = 0; i < length; i++)
                sum += digits[i] * (2 + (length - 1 - i) % 8);
            var remainder = sum % 11;
            if (digits[length] != (remainder < 2 ? 0 : 11 - remainder)) return false;
        }
        return true;
    }

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.Singleline;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private static string Text(string html) => Regex.Replace(WebUtility.HtmlDecode(
        Regex.Replace(html, "<[^>]+>", " ", Options, Limit)), @"\s+", " ", Options, Limit).Trim();

    public static MarketReading Parse(string html, string ticker, bool fund, string source, DateTimeOffset now)
    {
        var i10 = source == "investidor10";
        var clean = Regex.Replace(html, @"<(script|style)\b[^>]*>.*?</\1>", " ", Options, Limit);
        var heading = Regex.Match(clean, @"<h1\b[^>]*>(.*?)</h1>", Options, Limit);
        var title = Text(heading.Groups[1].Value);
        if (i10)
        {
            heading = Regex.Match(clean, @"<h1>\s*" + Regex.Escape(ticker) + @"\s*</h1>\s*<h2[^>]*>(.*?)</h2>", Options, Limit);
            if (!heading.Success) throw new InvalidDataException("Unexpected Investidor10 ticker");
            title = Text(heading.Groups[1].Value);
        }
        else
        {
            if (!title.StartsWith(ticker + " - ", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected Status Invest ticker");
            title = title[(ticker.Length + 3)..];
        }

        var text = Text(clean[heading.Index..]);
        string? Capture(string pattern)
        {
            var match = Regex.Match(text, pattern, Options, Limit);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }
        double? Number(string label, bool pct = false)
        {
            var raw = Capture(@"(?:^| )(?:" + label + @") (?:format_quote )?(?:help_outline )?(?:R\$ )?(-?\d+(?:\.\d{3})*,\d{1,4})" +
                (pct ? @" ?%" : @"(?= |$)(?! %)"));
            return double.TryParse(raw, NumberStyles.Number, CultureInfo.GetCultureInfo("pt-BR"), out var n)
                && double.IsFinite(n) ? n : null;
        }
        var values = new FundamentusRow(fund ? null : Number("P/ ?L"), Number("P/ ?VP"),
            fund ? null : Number("ROE", true), Number(@"DY(?: \(12M\))?|D\.Y|Dividend Yield", true),
            fund ? null : Number("EV/ ?EBITDA"), fund ? null : Number("ROIC", true),
            fund ? Number("FFO Yield", true) : null, fund ? Number("Vacância", true) : null,
            fund ? null : Number("LPA"), Number(@"VPA|Val\. patrim\. p/cota|Val\. patrimonial p/ cota"));
        if (values.Pl == null && values.Pvp == null && values.DividendYieldPct == null)
            throw new InvalidDataException("No recognized indicators");
        var id = Capture(@"\bCNPJ:? (\d{2}\.\d{3}\.\d{3}/\d{4}-\d{2})\b");
        var legal = Capture(@"(?:Nome da Empresa|Razão Social):? (.{2,180}?) CNPJ");
        var firm = i10 && !fund ? Capture(@"Valor de firma \? R\$ [^?]{1,50}?R\$ (\d{1,3}(?:\.\d{3})+)(?: |$)") : null;
        return new(source, now, values, title.Length is > 0 and <= 180 ? title : null,
            id != null && ValidCnpj(id) ? id : null, legal, i10 ? CashTable(text) : null,
            long.TryParse(firm?.Replace(".",""),out var value) && value > 0 ? value : null);
    }

    private static CashObservation[] CashTable(string text)
    {
        var start = text.IndexOf("tipo data com pagamento valor",StringComparison.OrdinalIgnoreCase);
        if (start < 0) return [];
        var rows = new List<CashObservation>();
        foreach (Match m in Regex.Matches(text.Substring(start,Math.Min(12000,text.Length-start)),
            @"\b(Dividendos?|JSCP|JCP) (\d{2}/\d{2}/\d{4}) (\d{2}/\d{2}/\d{4}) (\d+,\d+)",Options,Limit))
        {
            if (!DateOnly.TryParseExact(m.Groups[2].Value,"dd/MM/yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var record) ||
                !DateOnly.TryParseExact(m.Groups[3].Value,"dd/MM/yyyy",CultureInfo.InvariantCulture,DateTimeStyles.None,out var payment) ||
                payment < record || !double.TryParse(m.Groups[4].Value,NumberStyles.Number,CultureInfo.GetCultureInfo("pt-BR"),out var amount) ||
                !double.IsFinite(amount) || amount<=0) continue;
            rows.Add(new(record,payment,amount,m.Groups[1].Value.StartsWith("J",StringComparison.OrdinalIgnoreCase)));
            if (rows.Count >= 80) break;
        }
        return rows.Distinct().ToArray();
    }
}

public sealed record IndicatorCheck(string Selected, string Status, Dictionary<string, double> Values);
public sealed record ConsolidatedMarket(string AssetClass, DateTimeOffset CollectedAt, FundamentusRow Data,
    string? Name, string? Cnpj, string? LegalName, string IdentityStatus,
    Dictionary<string, IndicatorCheck> Checks, MarketReading[] Sources, string[] Unavailable)
{
    public OfficialIndicators? Official { get; init; }

    public ConsolidatedMarket Prefer(string ticker, OfficialIndicators? official, DateTimeOffset now)
    {
        var usable = official != null && official.Ticker == ticker && official.AssetClass == AssetClass &&
            official.CollectedAt.AddDays(1) > now && IdentityStatus != "conflict" &&
            (Cnpj == null || official.IssuerId == Cnpj);
        var checks = new Dictionary<string,IndicatorCheck>(Checks);
        double? Select(string key,double? alternate)
        {
            checks.TryGetValue(key,out var check);
            if (OfficialIndicators.Restricted(ticker,key) &&
                !(usable && key=="vacancyPct" && official!.Metrics.GetValueOrDefault(key)?.Status=="reviewed"))
            {
                if (check != null) checks[key] = check with { Selected = "withheld" };
                return null;
            }
            if (!usable || !official!.Metrics.TryGetValue(key,out var metric) || metric.Value is not double chosen)
                return usable && CollectedAt.AddDays(1)<=now ? null : alternate;
            var values = new Dictionary<string,double>(check?.Values ?? []) { [official.Source] = chosen };
            var tolerance = key.EndsWith("Pct") ? .5 : Math.Max(.01,values.Values.Max(Math.Abs)*.05);
            checks[key] = new(official.Source,values.Count==1 ? "single" :
                values.Values.Max()-values.Values.Min() <= tolerance ? "consistent" : "divergent",values);
            return chosen;
        }
        var data = Data with
        {
            Pl = Select("pl",Data.Pl), Pvp = Select("pvp",Data.Pvp), Lpa = Select("lpa",Data.Lpa),
            Vpa = Select("vpa",Data.Vpa), RoePct = Select("roePct",Data.RoePct),
            DividendYieldPct = Select("dividendYieldPct",Data.DividendYieldPct),
            EvEbitda = Select("evEbitda",Data.EvEbitda), RoicPct = Select("roicPct",Data.RoicPct),
            VacancyPct = Select("vacancyPct",Data.VacancyPct)
        };
        return this with { Data=data, Checks=checks, Official=usable ? official : null,
            LegalName=usable ? official!.Name ?? LegalName : LegalName,
            Cnpj=usable ? official!.IssuerId ?? Cnpj : Cnpj,
            CollectedAt=usable && official!.CollectedAt>CollectedAt ? official.CollectedAt : CollectedAt };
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
        double? Pick(string key, Func<FundamentusRow,double?> get, bool pct = false)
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
