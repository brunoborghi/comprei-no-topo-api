using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Intelligence;

// SharesInvesVolum contains month-to-date buys and sells in thousands of BRL.
// The effective session is printed in the table, not the bulletin's issue date.
public sealed partial class B3InvestorFlow(IHttpClientFactory clients, Func<bool>? enabled = null)
{
    /// Asked before each collection.
    public bool Enabled => enabled?.Invoke() ?? true;

    internal record Balance(DateOnly Day, long Foreign, long Institutional, long Individual, long Other);

    [GeneratedRegex(@"acumulados do início do mês até o dia (\d{2}/\d{2}/\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceDate();

    internal static Balance? Parse(JsonElement root, DateOnly issue)
    {
        if (root.GetProperty("status").GetInt32() != 4) return null;
        var table = root.GetProperty("table");
        if (table.GetProperty("name").GetString() != "SharesInvesVolum") return null;
        var columns = table.GetProperty("columns").EnumerateArray()
            .Select(x => x.GetProperty("friendlyName").GetString()).ToArray();
        // The internal key "Sales" actually holds a participation percentage.
        if (columns.Length < 4 || columns[0] != "Tipos de investidores" ||
            columns[1] != "Compras (R$) mil" || columns[3] != "Vendas (R$) mil") return null;
        var text = string.Join(" ", table.GetProperty("texts").EnumerateArray()
            .Select(x => x.GetProperty("textPt").GetString()));
        if (!DateOnly.TryParseExact(ReferenceDate().Match(text).Groups[1].Value, "dd/MM/yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
            day >= issue || issue.DayNumber - day.DayNumber > 12) return null;

        Dictionary<string, long> net = [];
        long volume = 0;
        foreach (var row in table.GetProperty("values").EnumerateArray())
        {
            if (row.GetArrayLength() < 4 || row[0].GetString() is not { } profile ||
                !row[1].TryGetInt64(out var buys) || !row[3].TryGetInt64(out var sells) ||
                buys is < 0 or > 10_000_000_000 || sells is < 0 or > 10_000_000_000 ||
                !net.TryAdd(profile, buys - sells)) return null;
            volume += buys;
        }
        // Up to one thousand BRL rounding difference per category.
        if (volume == 0 || net.Count != 5 || Math.Abs(net.Values.Sum()) > 5 ||
            !net.TryGetValue("Investidor Estrangeiro", out var foreign) ||
            !net.TryGetValue("Institucionais", out var institutional) ||
            !net.TryGetValue("Investidores Individuais", out var individual) ||
            !net.TryGetValue("Instituições Financeiras", out var financial) ||
            !net.TryGetValue("Outros", out var other)) return null;
        return new(day, foreign, institutional, individual, financial + other);
    }

    internal static List<InvestorFlowPoint> Daily(IEnumerable<Balance> balances, DateOnly[] calendar)
    {
        List<InvestorFlowPoint> points = [];
        var byDay = balances.GroupBy(x => x.Day).Where(g => g.Distinct().Count() == 1)
            .ToDictionary(g => g.Key, g => g.First());
        for (var i = 1; i < calendar.Length; i++)
        {
            var day = calendar[i];
            if (!byDay.TryGetValue(day, out var current)) continue;
            var previous = calendar[i - 1];
            if (day.DayNumber - previous.DayNumber > 7) continue;
            Balance basis = new(previous, 0, 0, 0, 0);
            if (day.Month == previous.Month && !byDay.TryGetValue(previous, out basis!)) continue;
            points.Add(new(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                (current.Foreign - basis.Foreign) / 1000d,
                (current.Institutional - basis.Institutional) / 1000d,
                (current.Individual - basis.Individual) / 1000d,
                (current.Other - basis.Other) / 1000d));
        }
        return points;
    }

    private static void RequireSuccess(HttpResponseMessage response, string stage)
    {
        // The upstream body may contain identifiers. Only report the stage and HTTP status.
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"BDI {stage} HTTP {(int)response.StatusCode}", null, response.StatusCode);
    }

    internal async Task<List<InvestorFlowPoint>> FetchAsync(DateOnly today, string? latest, CancellationToken ct)
    {
        using var client = clients.CreateClient("B3InvestorFlow");
        using var days = await client.GetAsync($"workdays?date={today:yyyy-MM-dd}", ct);
        RequireSuccess(days, "calendar");
        var dates = await days.Content.ReadFromJsonAsync<DateTime[]>(ct);
        var calendar = (dates ?? []).Select(DateOnly.FromDateTime).Where(d => d <= today)
            .Distinct().Order().TakeLast(30).ToArray();
        if (calendar.Length < 4 || today.DayNumber - calendar[^1].DayNumber > 7) return [];
        var issues = calendar.TakeLast(22);
        if (DateOnly.TryParseExact(latest, "yyyy-MM-dd", out var last))
            issues = issues.Where(d => d >= last.AddDays(-2));
        List<Balance> rows = [];
        foreach (var issue in issues.Reverse())
        {
            var path = $"SharesInvesVolum/{issue:yyyy-MM-dd}/{issue:yyyy-MM-dd}/1/20";
            using var response = await client.PostAsJsonAsync(path, new { }, ct);
            RequireSuccess(response, "bulletin");
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (Parse(json, issue) is { } item) rows.Add(item);
        }
        return Daily(rows, calendar);
    }
}
