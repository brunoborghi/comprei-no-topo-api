using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public static class IfixHistory
{
    public const string Url = "https://maisretorno.com/indice/ifix";

    public static Dictionary<string, decimal> Parse(string html, DateOnly today)
    {
        var result = new Dictionary<string, decimal>();
        var current = new DateOnly(today.Year, today.Month, 1);
        var limit = TimeSpan.FromMilliseconds(500);
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.Singleline;
        var months = "Jan Fev Mar Abr Mai Jun Jul Ago Set Out Nov Dez".Split(' ');
        var ordered = false;
        foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", options, limit))
        {
            var cells = Regex.Matches(row.Groups[1].Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>", options, limit)
                .Select(cell => WebUtility.HtmlDecode(Regex.Replace(cell.Groups[1].Value, "<[^>]*>", " ", options, limit)).Trim())
                .ToArray();
            if (cells.Length == 0) continue;
            if (cells[0].Equals("ANO", StringComparison.OrdinalIgnoreCase))
            {
                ordered = cells.Skip(2).Take(12).SequenceEqual(months, StringComparer.OrdinalIgnoreCase);
                continue;
            }
            if (!ordered || cells.Length != 16 || !cells[1].StartsWith("IFIX - ", StringComparison.Ordinal) ||
                !int.TryParse(cells[0], out var year) || year < current.Year - 5 || year > current.Year) continue;
            for (var month = 1; month <= 12; month++)
            {
                var date = new DateOnly(year, month, 1);
                if (date >= current || date < current.AddYears(-5)) continue;
                // Only the first percentage is the return. The next line compares it to IBOV.
                var value = Regex.Match(cells[month + 1], @"^(-?\d{1,2},\d{2})%", options, limit);
                if (value.Success && decimal.TryParse(value.Groups[1].Value.Replace(',', '.'),
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var pct))
                    result[date.ToString("yyyy-MM", CultureInfo.InvariantCulture)] = pct;
            }
        }
        return result;
    }
}
