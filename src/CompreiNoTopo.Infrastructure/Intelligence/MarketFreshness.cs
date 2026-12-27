using CompreiNoTopo.Infrastructure.Caching;
using System.Text.Json;
using System.Globalization;
using CompreiNoTopo.Application.DTOs;
using Microsoft.Extensions.Caching.Memory;
namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService
{
    public static List<FocusExpectationRow> PublishedWeeks(JsonElement rows, string collected)
    {
        var points = new List<(string Indicator, int Year, DateOnly Date, double Value)>();
        foreach (var row in rows.EnumerateArray())
        {
            var name = PickString(row, "Indicador");
            var value = PickDouble(row, "Mediana");
            var year = PickString(row, "DataReferencia") ?? PickDouble(row, "DataReferencia")?.ToString(CultureInfo.InvariantCulture);
            if (name == null || !int.TryParse(year, out var y) || y < 1900 || y > 9999 || value == null || !double.IsFinite(value.Value) ||
                PickDouble(row, "baseCalculo") is > 0 || !DateOnly.TryParseExact(PickString(row, "Data"), "yyyy-MM-dd", out var day)) continue;
            points.Add((name, y, day, value.Value));
        }
        List<FocusExpectationRow> result = [];
        foreach (var template in FocusDefinitions)
        {
            var key = template.Id switch { "cambio" => "Câmbio", "pib" => "PIB Total", _ => template.Indicator };
            var series = points.Where(p => p.Indicator == key).GroupBy(p => p.Year).OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.GroupBy(p => p.Date.AddDays(-(((int)p.Date.DayOfWeek + 6) % 7)))
                  .OrderBy(w => w.Key).TakeLast(8).Select(w => w.MaxBy(p => p.Date))
                  .Select(p => new FocusWeek(p.Date.ToString("yyyy-MM-dd"), p.Value)).ToList());
            if (series.Count == 0) continue;
            double? Latest(int y) => series.GetValueOrDefault(y)?.Last().Median;
            result.Add(template with
            {
                Y2026 = Latest(2026),
                Y2027 = Latest(2027),
                Y2028 = Latest(2028),
                Y2029 = Latest(2029),
                Weekly = series,
                WeeklyDelta = null,
                Trend4w = "N/D",
                Provenance = new("bcb_focus", "weekly", series.Values.Max(v => v.Last().Date), collected, "expectation")
            });
        }
        return result;
    }

    public static Observation RateStamp(string source, string frequency, string? date, string collected, string? revision = null)
    {
        var day = NormalizeIsoDate(date) ?? TryParseBrDateToIso(date ?? "") ?? date;
        if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out var d) || !DateTimeOffset.TryParse(collected, out var at))
            return new(source, frequency, null, collected, "undated", Revision: revision);
        var age = DateOnly.FromDateTime(at.UtcDateTime).DayNumber - d.DayNumber;
        return new(source, frequency, day, collected, age < 0 ? "invalid" : age > (frequency == "monthly" ? 45 : 5) ? "stale" : "observed", Revision: revision);
    }

    private static int FlowWidth(string range) => range == "30d" ? 22 : range == "12m" ? 252 : 1260;

    public static InvestorFlowPayload FlowWindow(string source, string range, string collected,
        List<InvestorFlowPoint> rows, IReadOnlyCollection<string>? missingSessions = null)
    {
        var width = FlowWidth(range);
        var frequency = range == "30d" ? "session" : range == "12m" ? "month" : "year";
        var dates = rows.Where(p => DateOnly.TryParseExact(p.Date, "yyyy-MM-dd", out _)).ToLookup(p => p.Date);
        var daily = dates.Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
        var latest = daily.Keys.Order(StringComparer.Ordinal).LastOrDefault();
        // Known gaps consume a calendar slot. Never borrow a balance from an older period.
        var gaps = (missingSessions ?? []).Where(d => DateOnly.TryParseExact(d, "yyyy-MM-dd", out _));
        var calendar = dates.Select(g => g.Key).Union(gaps).Where(d => string.CompareOrdinal(d, latest) <= 0)
            .Order(StringComparer.Ordinal).TakeLast(2 * width).ToList();
        List<InvestorFlowPoint> Observed(IEnumerable<string> days) =>
            days.Where(daily.ContainsKey).Select(d => daily[d]).ToList();
        var current = Observed(calendar.TakeLast(width));
        var complete = daily.Count == rows.Count && current.Count == width;
        var prior = complete && calendar.Count == 2 * width ? Observed(calendar.Take(width)) : null;
        var series = range == "30d" ? current : AggregateFlow(current, range == "12m" ? 7 : 4);
        return new(source, range, collected, SumFlow(current), series)
        {
            Frequency = frequency,
            ReferenceDate = latest,
            SessionCount = current.Count,
            Complete = complete,
            PreviousTotalsMn = prior?.Count == width ? SumFlow(prior) : null
        };
    }

    public static double? CompareFlow(InvestorFlowPayload now, InvestorFlowPayload before)
        => now.Complete && before.Complete && now.Frequency == before.Frequency && now.Range == before.Range &&
        now.Frequency != "unknown" && before.TotalsMn.ForeignMn > 0 ?
        Math.Round((now.TotalsMn.ForeignMn / before.TotalsMn.ForeignMn - 1) * 100, 2) : null;

    private bool Disabled(string adapter) => (Environment.GetEnvironmentVariable("DISABLED_MARKET_ADAPTERS") ?? "")
        .Split(',', StringSplitOptions.TrimEntries).Contains(adapter, StringComparer.OrdinalIgnoreCase);
    public static MacroSnapshotPayload Merge(MacroSnapshotPayload current, params MacroSnapshotPayload?[] saved)
    {
        var all = new[] { current }.Concat(saved.OfType<MacroSnapshotPayload>()).Where(x => x.Source != "reference" || x.RateSources != null).ToList();
        Dictionary<string, Observation> stamps = [];
        double? Best(string key, Func<MacroCurrentRates, double?> read)
        {
            var candidate = all.Where(x => read(x.CurrentRates) != null && x.RateSources?.ContainsKey(key) == true && x.RateSources[key].State != "invalid")
                .OrderByDescending(x => x.RateSources![key].ReferenceDate).ThenByDescending(x => x.RateSources![key].CollectedAt).FirstOrDefault();
            if (candidate == null) return null;
            var stamp = candidate.RateSources![key];
            stamps[key] = candidate == current ? stamp : stamp with { State = "retained" };
            return read(candidate.CurrentRates);
        }
        var rates = new MacroCurrentRates(Best("selicPct", x => x.SelicPct), Best("cdiPct", x => x.CdiPct), Best("ipca12mPct", x => x.Ipca12mPct), Best("usdBrl", x => x.UsdBrl));
        var curves = all.SelectMany(x => x.YieldCurves.Where(p => p.Provenance != null && p.Provenance.State != "invalid").Select(p => x == current ? p : p with { Provenance = p.Provenance! with { State = "retained" } }))
            .GroupBy(p => p.MaturityMonths).Select(g => g.OrderByDescending(p => p.Provenance!.ReferenceDate).First()).OrderBy(p => p.MaturityMonths).ToList();
        var focus = all.SelectMany(x => x.Focus.Where(p => p.Weekly != null && p.Provenance != null && p.Provenance.State != "invalid").Select(p => x == current ? p : p with { Provenance = p.Provenance! with { State = "retained" } }))
            .GroupBy(p => p.Id).Select(g => g.OrderByDescending(p => p.Provenance!.ReferenceDate).First()).ToList();
        return current with
        {
            CurrentRates = rates,
            Source = stamps.Count + curves.Count + focus.Count == 0 ? "unavailable" : "mixed",
            RateSources = stamps,
            YieldCurves = curves,
            Focus = focus,
            History8w = [],
            ReferenceDate = stamps.Values.Max(x => x.ReferenceDate) ?? ""
        };
    }
    private MacroSnapshotPayload MergeMacro(MacroSnapshotPayload current, MacroSnapshotPayload? dump)
    {
        _cache.TryGetValue("market18:last", out MacroSnapshotPayload? previous);
        var result = Merge(current, dump, previous);
        if (result.Source != "unavailable" && (previous == null || current.RateSources?.Count > 0 || current.Focus.Count > 0 || current.YieldCurves.Count > 0)) _cache.Store("market18:last", result, TimeSpan.FromDays(2));
        return result;
    }
}
