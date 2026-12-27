using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public static class FundamentusTable
{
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
