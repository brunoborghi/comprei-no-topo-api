using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed record FundamentusRow(double? Pl, double? Pvp, double? RoePct, double? DividendYieldPct,
    double? EvEbitda, double? RoicPct, double? FfoYieldPct, double? VacancyPct, double? Lpa = null, double? Vpa = null)
{
    public FundamentusRow Filter(string? disabled)
    {
        var off = (disabled ?? "").Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        double? Allow(string key, double? value) => off.Contains(key) ? null : value;
        return new(Allow("pl", Pl), Allow("pvp", Pvp), Allow("roePct", RoePct),
            Allow("dy12m", Allow("dividendYieldPct", DividendYieldPct)), Allow("evEbitda", EvEbitda),
            Allow("roicPct", RoicPct), Allow("ffoYieldPct", FfoYieldPct), Allow("vacancyPct", VacancyPct), Allow("lpa", Lpa), Allow("vpa", Vpa));
    }

    public DynamicAssetProfilePayload Fill(DynamicAssetProfilePayload profile, string source = "fundamentus")
    {
        var f = profile.Fundamentals;
        // The source's yield does not necessarily use the profile's 365-day window.
        var merged = f with { Pl = f.Pl ?? Pl, Pvp = f.Pvp ?? Pvp, RoePct = f.RoePct ?? RoePct, Lpa = f.Lpa ?? Lpa, Vpa = f.Vpa ?? Vpa };
        return merged == f ? profile : profile with { Fundamentals = merged, Source = profile.Source + "+" + source };
    }

    public static Dictionary<string, FundamentusRow> Parse(string html, bool fii)
    {
        var rows = new Dictionary<string, FundamentusRow>();
        var timeout = TimeSpan.FromSeconds(2);
        const RegexOptions options = RegexOptions.Singleline | RegexOptions.IgnoreCase;
        var cells = new Regex(@"<t[hd]\b[^>]*>(.*?)</t[hd]>", options, timeout);
        var tags = new Regex("<[^>]+>", options, timeout);
        string[] headers = [];
        foreach (Match tr in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", options, timeout))
        {
            var values = cells.Matches(tr.Groups[1].Value)
                .Select(m => WebUtility.HtmlDecode(tags.Replace(m.Groups[1].Value, "")).Trim()).ToArray();
            if (values.FirstOrDefault() == "Papel")
            {
                headers = values;
                continue;
            }
            if (values.Length == 0 || values.Length != headers.Length ||
                !Regex.IsMatch(values[0], @"^[A-Z0-9]{4}[0-9]{1,2}$")) continue;

            double? Read(string column, bool percent = false)
            {
                var index = Array.IndexOf(headers, column);
                if (index < 0) throw new InvalidDataException($"Missing Fundamentus column {column}");
                var raw = values[index];
                if (percent != raw.EndsWith('%')) return null;
                return double.TryParse(raw.TrimEnd('%'), NumberStyles.Number, CultureInfo.GetCultureInfo("pt-BR"),
                    out var n) && double.IsFinite(n) ? n : null;
            }

            if (Read("Cotação") is not > 0) continue;
            var pvp = Read("P/VP");
            var row = fii
                ? new FundamentusRow(null, pvp, null, Read("Dividend Yield", true), null, null,
                    Read("FFO Yield", true), Read("Vacância Média", true))
                : new FundamentusRow(Read("P/L"), pvp, Read("ROE", true), Read("Div.Yield", true),
                    Read("EV/EBITDA"), Read("ROIC", true), null, null);
            if (row.Pvp != null || row.Pl != null || row.DividendYieldPct != null) rows[values[0]] = row;
        }
        return rows;
    }
}
