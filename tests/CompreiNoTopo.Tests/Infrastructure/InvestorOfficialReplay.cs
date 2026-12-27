using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using static CompreiNoTopo.Application.UseCases.Portfolio.DividendArchive;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class InvestorHistoryReplay
{
    private static Disclosure[] Load(string directory, string hash)
    {
        var source = TestReleaseFiles.Source(new() { ["DIVIDEND_ARCHIVE_DIR"] = directory, ["DIVIDEND_ARCHIVE_SHA256"] = hash });
        return DividendArchive.Parse(source.ReadDividends(), hash);
    }

    [Fact]
    public void ReleaseRequiresDigestAndUniqueBusinessKeys()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var day = new DateOnly(2024, 2, 1);
            var item = new Disclosure("TEST11", day, day, 1, false, "fundosnet", "a", 1, new string('a', 64));
            string Write(params Disclosure[] rows)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(rows);
                var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                File.WriteAllBytes(Path.Combine(folder.FullName, key + ".json"), bytes);
                return key;
            }
            var key = Write(item);
            Assert.Equal(item, Assert.Single(Load(folder.FullName, key)));
            Assert.Throws<InvalidDataException>(() => Load(folder.FullName, Write(item, item with { Id = "b" })));
            Assert.Throws<InvalidDataException>(() => Load(folder.FullName, Write(item with { Pay = day.AddDays(-1) })));
            File.AppendAllText(Path.Combine(folder.FullName, key + ".json"), " ");
            Assert.Throws<InvalidDataException>(() => Load(folder.FullName, key));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void OfficialDisclosureIsIdempotentAndPreservesConflicts()
    {
        var day = new DateOnly(2024, 1, 2);
        var data = new Disclosure("TEST11", day, day.AddDays(5), 1, false, "fundosnet", "test", 1);
        var events = new List<HistoricalDividendEvent>();
        Assert.Equal("added", MergeDisclosure(events, data));
        Assert.Equal("confirmed", MergeDisclosure(events, data));
        Assert.Equal("conflict", MergeDisclosure(events, data with { Rate = 2 }));
        var pending = Assert.Single(events) with { PaymentDate = null };
        events.Clear();
        events.Add(pending);
        Assert.Equal("unresolved", MergeDisclosure(events, data with { Rate = 2 }));
        Assert.Equal("completed", MergeDisclosure(events, data));
        Assert.Equal(data.Pay, Assert.Single(events).PaymentDate);
    }

    static Dictionary<string, List<HistoricalDividendEvent>> ReadOfficial(string work, List<PortfolioTransaction> txs)
    {
        var folder = Path.Combine(work, "market14");
        var result = new Dictionary<string, List<HistoricalDividendEvent>>();
        foreach (var g in txs.Where(x => x.AssetClass is "Ações BR" or "FIIs").GroupBy(x => x.Ticker!))
        {
            var key = g.Key;
            var supplement = Path.Combine(folder, "b3", key + ".json");
            if (!File.Exists(supplement)) continue;
            var json = File.ReadAllText(supplement);
            var fund = g.First().AssetClass == "FIIs";
            var events = fund ? B3OfficialMarketDataService.ParseFundDividendsJson(key, json) :
                B3OfficialMarketDataService.ParseCompanyDividendsJson(key, json);
            if (!fund)
            {
                foreach (var path in Directory.GetFiles(Path.Combine(folder, "hist"), key + "-*.json"))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    var records = doc.RootElement.GetProperty("results").EnumerateArray().Where(x =>
                        x.TryGetProperty("typeStock", out var stock) && !string.IsNullOrWhiteSpace(stock.GetString()) &&
                        x.TryGetProperty("quotedPerShares", out var unit) && unit.ToString() == "1" &&
                        x.TryGetProperty("ratio", out var ratio) && ratio.ToString() == "1").ToList();
                    foreach (var right in B3OfficialMarketDataService.ParseCompanyDividendsJson(key, JsonSerializer.Serialize(new { cashDividends = records })))
                        if (!events.Any(e => e.RecordDate == right.RecordDate && e.Kind == right.Kind && Math.Abs(e.AmountPerShare!.Value - right.AmountPerShare!.Value) < 0.00000001))
                            events.Add(right);
                }
            }
            var first = DateOnly.Parse(g.Min(x => x.Date)!, Inv);
            result[key] = events.Where(x => x.RecordDate >= first && x.RecordDate <= Cut)
                .Select(x => new HistoricalDividendEvent(x.RecordDate!.Value, x.AmountPerShare!.Value, x.Currency, x.Kind == "jcp",
                    x.PaymentDate == null ? null : DateOnly.Parse(x.PaymentDate, Inv), x.Source, x.Label, x.Id, RecordDate: x.RecordDate))
                .ToList();
        }
        if (Environment.GetEnvironmentVariable("INV14_DISCLOSURES") == "1")
        {
            var rows = Environment.GetEnvironmentVariable("INV14_HASH") is { } hash ? Load(folder, hash) : JsonSerializer.Deserialize<Disclosure[]>(File.ReadAllText(Path.Combine(folder, "events14.json")))!;
            var log = new List<object>();
            foreach (var item in rows)
            {
                var status = "outside";
                if (result.TryGetValue(item.Ticker, out var events) && item.Record <= Cut &&
                    item.Record >= DateOnly.Parse(txs.Where(x => x.Ticker == item.Ticker).Min(x => x.Date)!, Inv))
                {
                    status = Reconcile(events, item, rows);
                }
                log.Add(new { item.Id, item.Source, status });
            }
            File.WriteAllText(Path.Combine(work, "merge14.json"), JsonSerializer.Serialize(log));
        }
        Assert.NotEmpty(result);
        return result;
    }

    static void WriteComparison(string work, ReturnReport report, DividendsConsolidatedSummary book,
        List<Dictionary<string, string>> reference, Dictionary<string, List<HistoricalDividendEvent>> sources)
    {
        var rights = book.IncomeBook!.Rights;
        var codes = report.Instruments.OrderBy(x => x.Key, StringComparer.Ordinal).Select((x, i) => (x.Key, id: $"I{i + 1:D3}")).ToDictionary(x => x.Key, x => x.id);
        var paid = rights.Where(x => x.Status == "paid").ToLookup(x => (x.Ticker, x.RecordDate, x.PaymentDate, x.Type == "JCP"));
        // Keep issuer income distinct from dividends. This is not proof of withholding.
        var issuerIncome = sources.SelectMany(pair => pair.Value.Where(e => e.Source == "b3" && e.Label == "Rendimento" &&
            e.EventId != null)
            .Select(e => (pair.Key, e.EventId))).ToHashSet();
        var matched = reference.Select((r, i) =>
        {
            var key = r["ticker"];
            var group = (key, r["data_com"], r["data_pagamento"], r["tipo"] == "JSCP");
            var candidates = paid[group].ToList();
            var count = reference.Count(p => p["ticker"] == key && p["data_com"] == group.Item2 && p["data_pagamento"] == group.Item3 && (p["tipo"] == "JSCP") == group.Item4);
            var separate = Environment.GetEnvironmentVariable("INV14_HASH") != null;
            var taxable = separate && r["tipo"] == "Rend. Trib.";
            if (separate && !group.Item4)
                count = reference.Count(p => p["ticker"] == key && p["data_com"] == group.Item2 && p["data_pagamento"] == group.Item3 && p["tipo"] == r["tipo"]);
            if (separate && r["tipo"] == "Dividendos")
                candidates.RemoveAll(x => x.Type == "Dividendo" && issuerIncome.Contains((key, x.EventId)));
            var unique = !taxable && candidates.Count == 1 && count == 1;
            var status = r["tipo"] == "Amortização" ? "amortization" : !sources.ContainsKey(key) ? "outside_source" :
                taxable ? "taxable_pending" : candidates.Count == 0 ? "no_dated_event" : !unique ? "ambiguous" :
                Math.Abs(candidates[0].GrossNative - Num(r["valor_bruto"])) <= 0.0100001 ? "gross_match" : "gross_diff";
            return new { id = codes[key], month = r["data_pagamento"][..7], status, net = unique && Math.Abs(candidates[0].NetBrl!.Value - Num(r["valor_liquido"])) <= 0.0100001 };
        }).ToList();
        var instruments = report.Instruments.Select(x => new
        {
            id = codes[x.Key],
            official = sources.ContainsKey(x.Key),
            events = sources.GetValueOrDefault(x.Key)?.Count ?? 0,
            eligible = rights.Count(r => r.Ticker == x.Key),
            payments = rights.Count(r => r.Ticker == x.Key && r.Status == "paid"),
            pending = rights.Count(r => r.Ticker == x.Key && r.Status == "missing_payment"),
            months = x.Points.Count,
            rates = x.Points.Count(p => p.ReturnPct != null)
        });
        var series = report.Classes.Concat(report.Instruments).Append(report.Portfolio).SelectMany(x => x.Points.Select(p =>
            new { scope = x.Scope, id = x.Scope == "instrument" ? codes[x.Key] : x.Key, month = p.Input.Month, available = p.ReturnPct != null, gap = p.Gap }));
        File.WriteAllText(Path.Combine(work, "inv14-official.json"), JsonSerializer.Serialize(new { matched, instruments, series }));
        File.WriteAllText(Path.Combine(work, "inv14-official-private.json"), JsonSerializer.Serialize(new { report, rights, codes }));
    }
}