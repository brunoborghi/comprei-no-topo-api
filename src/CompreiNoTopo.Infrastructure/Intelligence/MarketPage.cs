using CompreiNoTopo.Application.UseCases.Market;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Infrastructure.Intelligence;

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
            long.TryParse(firm?.Replace(".", ""), out var value) && value > 0 ? value : null);
    }

    private static CashObservation[] CashTable(string text)
    {
        var start = text.IndexOf("tipo data com pagamento valor", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return [];
        var rows = new List<CashObservation>();
        foreach (Match m in Regex.Matches(text.Substring(start, Math.Min(12000, text.Length - start)),
            @"\b(Dividendos?|JSCP|JCP) (\d{2}/\d{2}/\d{4}) (\d{2}/\d{2}/\d{4}) (\d+,\d+)", Options, Limit))
        {
            if (!DateOnly.TryParseExact(m.Groups[2].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var record) ||
                !DateOnly.TryParseExact(m.Groups[3].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var payment) ||
                payment < record || !double.TryParse(m.Groups[4].Value, NumberStyles.Number, CultureInfo.GetCultureInfo("pt-BR"), out var amount) ||
                !double.IsFinite(amount) || amount <= 0) continue;
            rows.Add(new(record, payment, amount, m.Groups[1].Value.StartsWith("J", StringComparison.OrdinalIgnoreCase)));
            if (rows.Count >= 80) break;
        }
        return rows.Distinct().ToArray();
    }
}
