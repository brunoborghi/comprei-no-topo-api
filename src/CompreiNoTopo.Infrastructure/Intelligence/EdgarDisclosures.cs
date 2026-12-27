using CompreiNoTopo.Application.UseCases.Market;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed class EdgarDisclosures(IHttpClientFactory clients, IConfiguration config, IMemoryCache cache)
{
    // Public identifiers from SEC submissions, including successor entities.
    private static readonly Dictionary<string, string> Registry = new()
    {
        ["AMR"] = "0001704715",
        ["ANT"] = "0002130357",
        ["BRK-B"] = "0001067983",
        ["CROX"] = "0001334036",
        ["GOOG"] = "0001652044",
        ["IRS"] = "0000933267",
        ["META"] = "0001326801",
        ["NVDA"] = "0001045810",
        ["PAM"] = "0001469395",
        ["SIRI"] = "0000908937",
        ["VNOM"] = "0002074176",
        ["NU"] = "0001691493"
    };
    private readonly SemaphoreSlim gate = new(1);
    private DateTimeOffset retryAt;

    private async Task<JsonDocument> Fetch(string url, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (retryAt > DateTimeOffset.UtcNow) throw new HttpRequestException("SEC backoff");
            using var client = clients.CreateClient("OfficialDisclosures");
            if (config["Fundamentals:SecContact"] is { Length: > 0 } contact)
                client.DefaultRequestHeaders.UserAgent.ParseAdd($"({contact})");
            await Task.Delay(200, ct);
            using var response = await client.GetAsync(url, ct);
            if ((int)response.StatusCode == 429) retryAt = DateTimeOffset.UtcNow.AddMinutes(10);
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        }
        finally { gate.Release(); }
    }

    public async Task Collect(OfficialIndicators result, CancellationToken ct)
    {
        var bdr = result.AssetClass == "BDRs";
        var ticker = bdr ? config["Fundamentals:Underlying:" + result.Ticker] ??
            (result.Ticker == "ROXO34" ? "NU" : null) : result.Ticker;
        if (ticker == null) { result.Issues.Add("underlying_required"); return; }
        var cik = config["Fundamentals:Cik:" + ticker] ?? Registry.GetValueOrDefault(ticker);
        if (cik == null)
        {
            var symbols = await cache.GetOrCreateAsync("sec:tickers", async e =>
            {
                e.SetSize(1);
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1);
                using var directory = await Fetch("https://www.sec.gov/files/company_tickers.json", ct);
                return directory.RootElement.EnumerateObject().Select(x => x.Value)
                    .GroupBy(x => x.GetProperty("ticker").GetString()!)
                    .ToDictionary(x => x.Key, x => x.First().GetProperty("cik_str").GetInt64().ToString("D10"));
            });
            cik = symbols?.GetValueOrDefault(ticker);
        }
        if (cik is not { Length: 10 } || !cik.All(char.IsAsciiDigit))
        { result.Issues.Add("cik_required"); return; }
        using var company = await Fetch($"https://data.sec.gov/submissions/CIK{cik}.json", ct);
        var root = company.RootElement;
        if (root.GetProperty("cik").ToString().PadLeft(10, '0') != cik ||
            !root.GetProperty("tickers").EnumerateArray().Any(t => t.GetString() == ticker))
            throw new InvalidDataException("SEC issuer mismatch");
        result.IssuerId = cik;
        result.Name = root.GetProperty("name").GetString();
        var recent = root.GetProperty("filings").GetProperty("recent");
        var index = Array.FindIndex(recent.GetProperty("form").EnumerateArray().ToArray(),
            x => x.GetString() is "10-K" or "20-F" or "10-Q" or "6-K" or "424B4");
        if (index >= 0)
        {
            result.LatestDisclosure = recent.GetProperty("accessionNumber")[index].GetString();
            result.LatestDisclosureDate = DateOnly.Parse(recent.GetProperty("filingDate")[index].GetString()!);
            result.LatestForm = recent.GetProperty("form")[index].GetString();
        }
        if (bdr) result.Issues.Add("issuer_only_verify_bdr_ratio");
        if (ticker is "PAM" or "IRS") result.Issues.Add("issuer_only_depositary_receipt");
        try
        {
            using var doc = await Fetch($"https://data.sec.gov/api/xbrl/companyfacts/CIK{cik}.json", ct);
            ParseAnnual(doc.RootElement, result);
            var annual = Array.FindIndex(recent.GetProperty("form").EnumerateArray().ToArray(),
                x => x.GetString() is "10-K" or "20-F");
            if (annual >= 0 && result.Published is { } published &&
                DateOnly.Parse(recent.GetProperty("filingDate")[annual].GetString()!) > published)
                result.Issues.Add("newer_annual_filing_not_structured");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        { result.Issues.Add("no_structured_annual_filing"); }
        if (!result.Issues.Any(x => x is "no_structured_annual_filing" or "newer_annual_filing_not_structured" or "old_fiscal_year")) return;
        var forms = recent.GetProperty("form").EnumerateArray().ToArray();
        var indexAnnual = Array.FindIndex(forms, x => x.GetString() is "10-K" or "20-F");
        DateOnly? target = indexAnnual >= 0 && DateOnly.TryParse(recent.GetProperty("reportDate")[indexAnnual].GetString(), out var end)
            ? end : null;
        try
        {
            using var client = clients.CreateClient("MarketPages");
            var symbol = Uri.EscapeDataString(ticker);
            var from = result.CollectedAt.AddYears(-3).ToUnixTimeSeconds();
            var to = result.CollectedAt.ToUnixTimeSeconds();
            var url = $"https://query1.finance.yahoo.com/ws/fundamentals-timeseries/v1/finance/timeseries/{symbol}?symbol={symbol}" +
                $"&type=annualNetIncome,annualOperatingRevenue,annualStockholdersEquity,annualTotalAssets&period1={from}&period2={to}";
            using var data = JsonDocument.Parse(await client.GetByteArrayAsync(url, ct));
            if (!Supplement(data.RootElement, ticker, target, result)) result.Issues.Add("annual_alternative_incomplete");
        }
        catch when (!ct.IsCancellationRequested) { result.Issues.Add("annual_alternative_unavailable"); }
    }

    internal static bool Supplement(JsonElement json, string symbol, DateOnly? target, OfficialIndicators result)
    {
        var values = new Dictionary<(string, DateOnly, string), double>();
        var today = DateOnly.FromDateTime(result.CollectedAt.UtcDateTime);
        foreach (var series in json.GetProperty("timeseries").GetProperty("result").EnumerateArray())
        {
            var meta = series.GetProperty("meta");
            if (meta.GetProperty("symbol")[0].GetString() != symbol) return false;
            var key = meta.GetProperty("type")[0].GetString()!;
            if (!series.TryGetProperty(key, out var points)) continue;
            foreach (var p in points.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.Object || p.GetProperty("periodType").GetString() != "12M" ||
                    !DateOnly.TryParse(p.GetProperty("asOfDate").GetString(), out var date) || date > today ||
                    p.GetProperty("currencyCode").GetString() is not { Length: 3 } currency ||
                    !p.GetProperty("reportedValue").GetProperty("raw").TryGetDouble(out var raw) || !double.IsFinite(raw)) continue;
                if (!values.TryAdd((key, date, currency), raw)) return false;
            }
        }
        var candidates = values.Keys.Where(k => k.Item1 == "annualNetIncome" && k.Item2.AddMonths(18) >= today &&
            (target == null || k.Item2 == target) && (result.Period == null || k.Item2 > result.Period))
            .OrderByDescending(k => k.Item2).ToArray();
        if (candidates.Length == 0 || candidates.Count(k => k.Item2 == candidates[0].Item2) != 1) return false;
        var (_, period, unit) = candidates[0];
        if (!values.TryGetValue(("annualStockholdersEquity", period, unit), out var equity) ||
            !values.TryGetValue(("annualTotalAssets", period, unit), out var assets) || assets <= 0 || equity > assets) return false;
        var income = values[("annualNetIncome", period, unit)];
        result.Metrics.Clear();
        result.Period = period;
        result.Published = null;
        result.Filing = null;
        result.Issues.Remove("old_fiscal_year");
        result.Issues.Add("provisional_yahoo_annual");
        void Put(string key, double n, string tag) => result.Add(key, n, unit, "Yahoo Finance " + tag, "provisional");
        Put("netIncome", income, "annualNetIncome");
        Put("equity", equity, "annualStockholdersEquity");
        Put("assets", assets, "annualTotalAssets");
        if (values.TryGetValue(("annualOperatingRevenue", period, unit), out var revenue))
            Put("operatingRevenue", revenue, "annualOperatingRevenue");
        if (equity > 0 && values.TryGetValue(("annualStockholdersEquity", period.AddYears(-1), unit), out var opening) && opening > 0)
            result.Add("roePct", 200 * income / (equity + opening), "%", "Yahoo Finance annual income / mean equity", "provisional");
        return true;
    }

    private sealed record Fact(string Tag, string Unit, DateOnly End, DateOnly Filed, string Accession, double Value, DateOnly? Start);
    internal static void ParseAnnual(JsonElement json, OfficialIndicators result)
    {
        if (json.GetProperty("cik").ToString().PadLeft(10, '0') != result.IssuerId)
            throw new InvalidDataException("SEC facts mismatch");
        var facts = new List<Fact>();
        string[] profit = ["NetIncomeLoss", "ProfitLossAttributableToOwnersOfParent", "ProfitLoss"];
        string[] revenue = ["RevenueFromContractWithCustomerExcludingAssessedTax", "Revenues", "Revenue", "SalesRevenueNet"];
        string[] equity = ["StockholdersEquity", "EquityAttributableToOwnersOfParent", "Equity"];
        foreach (var ns in json.GetProperty("facts").EnumerateObject().Where(n => n.Name is "us-gaap" or "ifrs-full"))
            foreach (var field in ns.Value.EnumerateObject())
            {
                bool instant = equity.Contains(field.Name) || field.Name == "Assets";
                if (!instant && !profit.Contains(field.Name) && !revenue.Contains(field.Name)) continue;
                foreach (var unit in field.Value.GetProperty("units").EnumerateObject().Where(u => u.Name.Length == 3))
                    foreach (var item in unit.Value.EnumerateArray())
                    {
                        if (item.GetProperty("form").GetString() is not ("10-K" or "20-F" or "10-K/A" or "20-F/A")) continue;
                        var end = DateOnly.Parse(item.GetProperty("end").GetString()!);
                        var filed = DateOnly.Parse(item.GetProperty("filed").GetString()!);
                        if (filed > DateOnly.FromDateTime(result.CollectedAt.UtcDateTime) || end > filed) continue;
                        if (!instant && (!item.TryGetProperty("start", out var from) ||
                            end.DayNumber - DateOnly.Parse(from.GetString()!).DayNumber is < 350 or > 380)) continue;
                        facts.Add(new(field.Name, unit.Name, end, filed, item.GetProperty("accn").GetString()!, item.GetProperty("val").GetDouble(),
                            instant ? null : DateOnly.Parse(item.GetProperty("start").GetString()!)));
                    }
            }
        var latest = facts.Where(f => profit.Contains(f.Tag)).OrderByDescending(x => x.End)
            .ThenByDescending(x => x.Filed).FirstOrDefault();
        if (latest == null) { result.Issues.Add("no_structured_annual_filing"); return; }
        var same = facts.Where(f => f.Accession == latest.Accession && f.Unit == latest.Unit).ToArray();
        double? Read(DateOnly date, string[] tags) => tags.Select(tag =>
            same.FirstOrDefault(f => f.Tag == tag && f.End == date)?.Value).FirstOrDefault(v => v.HasValue);
        result.Period = latest.End;
        result.Published = latest.Filed;
        result.Filing = latest.Accession;
        if (latest.End.AddMonths(18) < DateOnly.FromDateTime(result.CollectedAt.UtcDateTime))
            result.Issues.Add("old_fiscal_year");
        var income = Read(latest.End, profit);
        var sales = Read(latest.End, revenue);
        var closing = Read(latest.End, equity);
        var opening = Read(latest.Start!.Value.AddDays(-1), equity);
        result.Add("netIncome", income, latest.Unit, "SEC annual income");
        result.Add("revenue", sales, latest.Unit, "SEC annual revenue");
        result.Add("equity", closing, latest.Unit, "SEC equity");
        result.Add("assets", Read(latest.End, ["Assets"]), latest.Unit, "SEC assets");
        if (opening > 0 && closing > 0)
            result.Add("roePct", 200 * income / (opening + closing), "%", "annual income / mean equity");
        if (sales > 0) result.Add("netMarginPct", 100 * income / sales, "%", "annual income / revenue");
    }
}
