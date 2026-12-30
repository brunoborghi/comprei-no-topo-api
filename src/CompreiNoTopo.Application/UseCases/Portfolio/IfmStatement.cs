using System.Globalization;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class IfmStatementSource : IStatementSource
{
    // One plan, one asset: the profile is how the plan is invested, not another holding.
    // A profile switch changes the number of units and the ledger says so in one row.
    public PlanSource Plan { get; } = new("ifm", "Previdência / Outros", new Dictionary<string, string>
    {
        ["B3"] = "PREV-IFM-B3",
        ["B3 Agressivo"] = "PREV-IFM-B3",
        ["B3 Moderado"] = "PREV-IFM-B3",
        ["B3 Conservador"] = "PREV-IFM-B3"
    });

    public PlanStatement Parse(IReadOnlyList<StatementWord> words) => IfmStatementParser.Parse(words);
}

// Reads the "Histórico de Movimentações" of the IFM participant portal.
// Text order is not stable between PDF libraries, so money columns are assigned by
// position. Only the plan identifiers and the table are read: the participant's
// name, document and registration in the page header are never kept.
public static class IfmStatementParser
{
    // Hand-written matchers: generated regular expressions read host settings.
    private static bool Fixed(string text, int decimals, bool grouped)
    {
        var comma = text.Length - decimals - 1;
        if (comma < 1 || text[comma] != ',') return false;
        for (var i = 0; i < text.Length; i++)
            if (i != comma && !char.IsAsciiDigit(text[i]) && !(grouped && i < comma && text[i] == '.' && i > 0)) return false;
        return true;
    }
    private static bool IsMoney(string text) => Fixed(text.StartsWith('-') ? text[1..] : text, 2, true);
    private static bool IsQuote(string text) => Fixed(text, 4, false);
    private static bool IsPercent(string text) =>
        Fixed(text.StartsWith('(') && text.EndsWith(')') ? text[1..^1] : text, 2, false);
    private static bool IsMonth(string text) => text.Length == 10 && text.StartsWith("01/", StringComparison.Ordinal) &&
        text[5] == '/' && text.Where((_, i) => i is not (2 or 5)).All(char.IsAsciiDigit);

    private static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");
    private static decimal Number(string text) => decimal.Parse(text, NumberStyles.Number, Br);

    private static List<List<StatementWord>> Lines(IEnumerable<StatementWord> words)
    {
        var lines = new List<List<StatementWord>>();
        foreach (var page in words.GroupBy(w => w.Page).OrderBy(g => g.Key))
        {
            List<StatementWord>? line = null;
            foreach (var word in page.OrderByDescending(w => w.Bottom))
            {
                // The header of a block sits a point above its Total row.
                if (line == null || line[0].Bottom - word.Bottom > 2.5) lines.Add(line = []);
                line.Add(word);
            }
        }
        foreach (var line in lines) line.Sort((a, b) => a.Left.CompareTo(b.Left));
        return lines;
    }

    public static PlanStatement Parse(IReadOnlyList<StatementWord> words)
    {
        var lines = Lines(words);
        string? After(params string[] labels)
        {
            foreach (var line in lines)
                for (var i = 0; i + labels.Length < line.Count; i++)
                    if (labels.Select((label, n) => line[i + n].Text == label).All(x => x)) return line[i + labels.Length].Text;
            return null;
        }
        static string? Digits(string? text) =>
            text == null ? null : new string(text.Where(char.IsDigit).ToArray()).TrimStart('0') is { Length: > 0 } d ? d : null;

        var titles = lines.FirstOrDefault(l => l.Any(w => w.Text == "Movimento") && l.Any(w => w.Text == "Saldo"));
        var yieldTitle = titles?.LastOrDefault(w => w.Text == "Rentab.");
        var movementTitle = titles?.First(w => w.Text == "Movimento");
        if (titles == null || yieldTitle == null || yieldTitle.Left < movementTitle!.Left)
            return new(Digits(After("CNPB:")), Digits(After("CNPJ", "Plano:")), [], 0);
        double[] columns = [movementTitle.Right, yieldTitle.Right, titles.First(w => w.Text == "Saldo").Right];
        var table = lines.IndexOf(titles);

        var blocks = new List<StatementBlock>();
        var unparsed = 0;
        (DateOnly Month, string Profile, decimal Quote, decimal Pct)? head = null;
        var rows = new Dictionary<string, StatementOrigin>();
        void Abandon()
        {
            if (head != null || rows.Count > 0) unparsed++;
            head = null;
            rows.Clear();
        }
        foreach (var line in lines.Skip(table + 1))
        {
            var label = line.FirstOrDefault(w => w.Text is "Participante" or "Patrocinadora" or "Total");
            // A reference date printed in a page header is not a block.
            var month = line.FirstOrDefault(w => w.Left < movementTitle.Left && IsMonth(w.Text));
            if (label == null && month == null)
            {
                if (line.Any(w => IsMoney(w.Text) || IsQuote(w.Text))) unparsed++;
                continue;
            }
            if (month != null)
            {
                var left = line.Where(w => w != month && (label == null || w.Left < label.Left)).ToList();
                var quote = left.Where(w => IsQuote(w.Text)).ToList();
                var pct = left.Where(w => IsPercent(w.Text)).ToList();
                var profile = string.Join(' ', left.Where(w => !quote.Contains(w) && !pct.Contains(w)).Select(w => w.Text));
                if (head != null || quote.Count != 1 || pct.Count != 1 || profile == "" ||
                    !DateOnly.TryParseExact(month.Text, "dd/MM/yyyy", Br, DateTimeStyles.None, out var first))
                { Abandon(); unparsed++; continue; }
                var negative = pct[0].Text.StartsWith('(');
                head = (first, profile, Number(quote[0].Text), Number(pct[0].Text.Trim('(', ')')) * (negative ? -1 : 1));
            }
            if (label != null)
            {
                var values = line.Where(w => w.Left > label.Right && IsMoney(w.Text)).ToList();
                var slots = values.Select(v => Array.IndexOf(columns, columns.MinBy(c => Math.Abs(c - v.Right)))).ToArray();
                if (rows.ContainsKey(label.Text) || values.Count != 3 || !slots.SequenceEqual([0, 1, 2]) ||
                    line.Count(w => w.Left > label.Right) != 3)
                { Abandon(); unparsed++; continue; }
                rows[label.Text] = new(Number(values[0].Text), Number(values[1].Text), Number(values[2].Text));
            }
            if (head is { } h && rows.Count == 3)
            {
                blocks.Add(new(h.Month, h.Profile, h.Quote, h.Pct, rows["Participante"], rows["Patrocinadora"], rows["Total"]));
                head = null;
                rows.Clear();
            }
        }
        Abandon();
        return new(Digits(After("CNPB:")), Digits(After("CNPJ", "Plano:")), blocks, unparsed);
    }
}
