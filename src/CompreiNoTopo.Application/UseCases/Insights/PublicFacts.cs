using System.Globalization;
using System.Text.Json.Nodes;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Insights;

/// Public data of an issuer, as the model receives it: percentages, multiples and dates. Revenue and profit go as changes,
/// so that no amount in reais leaves. Every change is calculated here. What is missing is left out, never zero.
public static class PublicFacts
{
    private const int ThesisQuarters = 5, ThesisMonths = 12;

    /// Reference is the end of the latest period. Null when there is no number to speak about.
    public sealed record Reading(string Reference, JsonObject Data);

    /// The last five quarters, each against the same one of the year before, and the debt.
    public static Reading? Company(string ticker, CvmFinancialsPayload report)
    {
        var quarters = Quarters(report);
        if (quarters.Count == 0) return null;
        var last = quarters.Keys.Max();
        var rows = quarters.Keys.Order().TakeLast(ThesisQuarters).Select(key =>
        {
            var (row, before) = (quarters[key], quarters.GetValueOrDefault(key - 4));
            var facts = Quarter(row);
            Add(facts, "receitaContraUmAnoAntesPct", Change(row.RevenueBn, before?.RevenueBn));
            Add(facts, "lucroContraUmAnoAntesPct", Change(row.NetIncomeBn, before?.NetIncomeBn));
            return (JsonNode)facts;
        }).ToArray();
        var data = new JsonObject { ["ativo"] = ticker, ["trimestres"] = new JsonArray(rows) };
        Add(data, "dividaLiquidaSobreEbitda", report.Ratios.NetDebtToEbitda);
        Add(data, "roePct", report.Ratios.RoePct);
        return Read(quarters[last].EndDate!, data);
    }

    /// The last quarter against the one before and the same one of the year before.
    public static Reading? Earnings(string ticker, CvmFinancialsPayload report)
    {
        var quarters = Quarters(report);
        if (quarters.Count == 0) return null;
        var key = quarters.Keys.Max();
        var (last, before, year) = (quarters[key], quarters.GetValueOrDefault(key - 1), quarters.GetValueOrDefault(key - 4));
        var data = new JsonObject { ["ativo"] = ticker, ["ultimoTrimestre"] = Quarter(last) };
        if (before is not null) data["trimestreAnterior"] = Quarter(before);
        if (year is not null) data["mesmoTrimestreDoAnoAnterior"] = Quarter(year);
        var changes = new JsonObject();
        foreach (var (other, name) in new[] { (before, "ContraTrimestreAnterior"), (year, "ContraUmAnoAntes") })
        {
            Add(changes, "receita" + name + "Pct", Change(last.RevenueBn, other?.RevenueBn));
            Add(changes, "lucro" + name + "Pct", Change(last.NetIncomeBn, other?.NetIncomeBn));
            Add(changes, "margemLiquida" + name + "Pp", last.NetMarginPct - other?.NetMarginPct);
        }
        if (changes.Count > 0) data["variacoes"] = changes;
        return Read(last.EndDate!, data);
    }

    /// The last twelve months, and the vacancy filed in them.
    public static Reading? Fund(string ticker, FiiReading fund)
    {
        var months = fund.History.OrderBy(m => m.ReferenceDate, StringComparer.Ordinal).TakeLast(ThesisMonths).ToArray();
        if (months.Length == 0) return null;
        var data = new JsonObject
        {
            ["ativo"] = ticker,
            ["meses"] = new JsonArray([.. months.Select(m =>
            {
                var facts = new JsonObject { ["data"] = m.ReferenceDate };
                Add(facts, "precoSobreValorPatrimonial", m.Pvp);
                Add(facts, "dividendYield12mPct", m.DividendYield12mPct);
                return (JsonNode)facts;
            })])
        };
        var vacancy = fund.VacancyHistory.Where(v => v.VacancyPct is not null && string.CompareOrdinal(v.ReferenceDate, months[0].ReferenceDate) >= 0)
            .OrderBy(v => v.ReferenceDate, StringComparer.Ordinal)
            .Select(v => (JsonNode)new JsonObject { ["data"] = v.ReferenceDate, ["vacanciaPct"] = Math.Round(v.VacancyPct!.Value, 2) }).ToArray();
        if (vacancy.Length > 0) data["vacancia"] = new JsonArray(vacancy);
        return Read(months[^1].ReferenceDate, data);
    }

    private static JsonObject Quarter(CvmIncomeRow row)
    {
        var facts = new JsonObject { ["trimestre"] = row.Period };
        Add(facts, "margemLiquidaPct", row.NetMarginPct);
        Add(facts, "margemEbitdaPct", row.RevenueBn > 0 ? row.EbitdaBn / row.RevenueBn * 100 : null);
        if (row.NetIncomeBn is { } result) facts["resultado"] = result < 0 ? "prejuízo" : "lucro";
        return facts;
    }

    /// By the number of the quarter, so that a missing one is not taken for the one before.
    private static Dictionary<int, CvmIncomeRow> Quarters(CvmFinancialsPayload report)
    {
        var found = new Dictionary<int, CvmIncomeRow>();
        foreach (var row in report.Incomes)
            if (DateOnly.TryParseExact(row.EndDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                found[end.Year * 4 + (end.Month - 1) / 3] = row;
        return found;
    }

    /// Only from a positive base: the change from a loss says nothing.
    private static double? Change(double? now, double? before) => before > 0 ? (now / before - 1) * 100 : null;

    private static void Add(JsonObject target, string name, double? value)
    {
        if (value is { } number && double.IsFinite(number)) target[name] = Math.Round(number, 2);
    }

    private static Reading? Read(string reference, JsonObject data) => Numbers(data).Any() ? new(reference, data) : null;

    /// Every number of what goes to the model.
    public static IEnumerable<double> Numbers(JsonNode? node) => node switch
    {
        JsonObject o => o.SelectMany(p => Numbers(p.Value)),
        JsonArray a => a.SelectMany(Numbers),
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number =>
            double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? [number] : [],
        _ => []
    };
}
