using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualBasic.FileIO;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class InvestorHistoryReplay
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static readonly DateOnly Cut = new(2026, 12, 20);
    static double Num(string s) => double.Parse(s, Inv);
    static List<Dictionary<string, string>> Csv(string folder, string suffix)
    {
        using var csv = new TextFieldParser(Path.Combine(folder, $"carteira_investidor10_{suffix}.csv"), Encoding.UTF8);
        csv.SetDelimiters(",");
        var keys = csv.ReadFields()!;
        var rows = new List<Dictionary<string, string>>();
        while (!csv.EndOfData)
        {
            var values = csv.ReadFields()!;
            Assert.Equal(keys.Length, values.Length);
            rows.Add(keys.Zip(values).ToDictionary(x => x.First, x => x.Second));
        }
        return rows;
    }

    [Trait("Category", "Integration"), Trait("Suite", "Optional")]
    [IntegrationFact("INV14_EXPORT", null)]
    public async Task LocalOnly()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder();
        var settings = Microsoft.Extensions.Configuration.EnvironmentVariablesExtensions.AddEnvironmentVariables(config).Build();
        var releases = new PortfolioReleases(new CompreiNoTopo.Infrastructure.Market.FilePortfolioReleaseSource(settings));
        var directory = Environment.GetEnvironmentVariable("INV14_EXPORT");
        Assert.False(string.IsNullOrWhiteSpace(directory));
        Assert.Equal("127.0.0.1:18614", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var work = Environment.GetEnvironmentVariable("INV14_BUILD")!;
        string Source(string source) => Path.Combine(work, "market14", source + ".data");
        var raw = Csv(directory, "movimentacoes");
        Assert.Equal(1682, raw.Count);
        Assert.Equal(raw.Count, raw.Select(r => r["id_movimentacao"]).Distinct().Count());
        var distributions = Csv(directory, "proventos");
        var web = Path.Combine(work, "inv14-recebidos.json");
        var extended = File.Exists(web);
        if (extended)
        {
            var rows = JsonSerializer.Deserialize<string[][]>(File.ReadAllText(web))!;
            Assert.Equal(1259, rows.Length);
            static string Iso(string s) => DateOnly.ParseExact(s, "dd/MM/yyyy", Inv).ToString("yyyy-MM-dd", Inv);
            static string Amount(string value) => decimal.Parse(value.Replace("R$", "").Trim(), CultureInfo.GetCultureInfo("pt-BR")).ToString(Inv);
            var classes = raw.GroupBy(x => x["ticker"]).ToDictionary(x => x.Key, x => x.First()["classe_ativo"]);
            var fromWeb = rows.Select(x => new Dictionary<string, string>
            {
                ["ticker"] = x[0],
                ["classe_ativo"] = classes[x[0]],
                ["status"] = x[2],
                ["tipo"] = x[3].Split('\n')[0].Trim(),
                ["data_com"] = Iso(x[4]),
                ["data_pagamento"] = Iso(x[5]),
                ["quantidade"] = Amount(x[6]),
                ["valor_por_cota"] = Amount(x[7]),
                ["valor_bruto"] = Amount(x[8]),
                ["valor_liquido"] = Amount(x[9]),
                ["moeda"] = "BRL"
            }).ToList();
            Assert.All(fromWeb, x => Assert.True(x["status"] == "Pago" && DateOnly.Parse(x["data_pagamento"], Inv) <= Cut));
            // Replace the overlapping paid window, never concatenate two feeds for it.
            distributions = fromWeb.Concat(distributions.Where(x => x["status"] != "Pago")).ToList();
        }
        var payments = distributions.Where(x => x["status"] == "Pago" && DateOnly.Parse(x["data_pagamento"], Inv) <= Cut).ToList();
        Assert.Equal(extended ? 1259 : 190, payments.Count);
        var incomeChecks = Csv(directory, "proventos_mensais").Select(row =>
        {
            var month = row["ano"] + "-" + row["mes"].PadLeft(2, '0');
            var events = payments.Where(x => x["data_pagamento"].StartsWith(month, StringComparison.Ordinal)).ToList();
            var comparable = events.Count > 0 && events.All(x => x["moeda"] == row["moeda"]) && row["valor_proventos"] != "";
            decimal? diff = comparable ? Math.Abs(events.Sum(x => decimal.Parse(x["valor_liquido"], Inv)) - decimal.Parse(row["valor_proventos"], Inv)) : null;
            return new { month, paid = events.Count, comparison = diff == null ? "no_detail" : diff == 0 ? "same" : diff <= 0.01m ? "cent" : "different" };
        }).ToList();
        var expected = Csv(directory, "posicoes");
        Assert.Equal(39, expected.Count);
        var uid = "audit-" + Guid.NewGuid().ToString("N") + "@example.test";
        var txs = raw.Select((r, n) => new PortfolioTransaction($"m{n:D5}", uid, r["data"], r["tipo_operacao"] == "Conversão" ? "Conversão" : "Negociação",
            r["tipo_operacao"] == "Conversão" ? r["tipo_ordem_original"] : r["tipo_operacao"],
            r["ticker"].Trim().ToUpperInvariant(), r["classe_ativo"], Num(r["quantidade"]), Num(r["preco_unitario"]),
            Num(r["valor_total"]), 0, "Confirmado", "", Currency: r["moeda"], YieldCurve: r["classe_ativo"] == "Renda Fixa" ? FixedIncomeYieldEngine.TryExtractCurveFromText(r["nome_ativo"]) : null,
            ExternalId: "inv10:" + r["id_movimentacao"], EventFactor: r["fator_multiplicador"] == "" ? null : Num(r["fator_multiplicador"]))).ToList();
        Assert.All(txs, x => Assert.True(DateOnly.Parse(x.Date, Inv) <= Cut));
        var symbols = txs.Select(t => t.Ticker!).ToHashSet();
        var closes = new Dictionary<string, IReadOnlyDictionary<string, double>>();
        var watch = Stopwatch.StartNew();
        for (int year = 2020; year <= 2026; year++)
        {
            using var zip = ZipFile.OpenRead(Source(year.ToString()));
            using var reader = new StreamReader(zip.Entries.Single().Open(), Encoding.Latin1);
            using var limited = new UntilCut(reader);
            foreach (var (key, series) in B3OfficialMarketDataService.ParseCotahistStream(limited, symbols))
            {
                var merged = closes.TryGetValue(key, out var previous) ? new Dictionary<string, double>(previous) : new();
                foreach (var (month, price) in series) merged[month] = price;
                closes[key] = merged;
            }
        }
        var puLines = File.ReadLines(Source("pu"), Encoding.Latin1).Where((s, n) => n == 0 ||
            DateOnly.TryParseExact(s.Split(';').ElementAtOrDefault(2), "dd/MM/yyyy", Inv, DateTimeStyles.None, out var day) && day <= Cut);
        var pu = TreasuryPriceService.ParseTesouroTransparenteCsvWithHistory(new StringReader(string.Join("\n", puLines)));
        var cdi = TreasuryPriceService.ParseBcbDailySeries(File.ReadAllText(Source("12")));
        var fx = TreasuryPriceService.ParseBcbMonthlyLastValueSeries(File.ReadAllText(Source("1")));
        var sources = ReadOfficial(work, txs);
        var dailyPtax = TreasuryPriceService.ParseBcbDailySeries(File.ReadAllText(Source("1")));
        if (Environment.GetEnvironmentVariable("INV14_INDEPENDENT") == "1")
        {
            using var history = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(work, releases.Versions.Prices == null && Environment.GetEnvironmentVariable("INV14_HISTORY") == "1" ? "14-extended.json" : "14-independent.json")));
            Assert.Equal(releases.Versions.Dividends, history.RootElement.GetProperty("release").GetString());
            foreach (var symbol in history.RootElement.GetProperty("usd").EnumerateObject())
            {
                var trades = txs.Where(t => t.Ticker == symbol.Name).ToArray();
                Assert.NotEmpty(trades);
                Assert.All(trades, t => Assert.Equal("USD", t.Currency));
                var prices = closes.TryGetValue(symbol.Name, out var prior)
                    ? new Dictionary<string, double>(prior) : new();
                foreach (var point in symbol.Value.EnumerateObject())
                {
                    var day = DateOnly.ParseExact(point.Value.GetProperty("day").GetString()!, "yyyy-MM-dd", Inv);
                    Assert.Equal(point.Name, day.ToString("yyyy-MM", Inv));
                    Assert.True(new DateOnly(day.Year, day.Month, 1).AddMonths(1).AddDays(-1) <= Cut);
                    Assert.DoesNotContain(trades, t => t.Type == "Desdobramento" && DateOnly.Parse(t.Date, Inv) >= day);
                    var price = double.Parse(point.Value.GetProperty("price").GetString()!, Inv);
                    Assert.True(price > 0 && double.IsFinite(price));
                    Assert.True(prices.TryAdd(point.Name, price));
                }
                closes[symbol.Name] = prices;
            }
        }
        var sourceMs = watch.ElapsedMilliseconds;
        var ctx = new ConsolidationMarketContext(AsOfDate: Cut, HistoricalDailyCdiPct: cdi, MonthlyUsdBrl: fx,
            TreasuryUnitPrices: pu.LatestPrices, HistoricalMonthlyTreasuryPu: pu.MonthlyHistory, MonthlyClosesByTicker: closes, RawCloseTickers: closes.Keys.ToHashSet(),
            DailyPtaxSales: dailyPtax, CorporateDividendsByTicker: sources, IncomeMonths: new Dictionary<string, IReadOnlySet<string>>(), IncomeUnavailable: symbols);
        ctx = releases.Prices(ctx);
        if (Environment.GetEnvironmentVariable("INV14_MONTHLY") == "1")
        {
            using var proof = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(work, "14-months-private.json")));
            var header = proof.RootElement;
            Assert.NotNull(releases.Versions.Dividends);
            Assert.Equal(releases.Versions.Dividends, header.GetProperty("release").GetString());
            Assert.Equal(Cut.ToString("yyyy-MM-dd", Inv), header.GetProperty("through").GetString());
            var months = new Dictionary<string, IReadOnlySet<string>>();
            foreach (var entry in header.GetProperty("months").EnumerateObject())
            {
                Assert.Contains(entry.Name, symbols);
                var verified = new HashSet<string>();
                foreach (var value in entry.Value.EnumerateArray())
                {
                    var key = value.GetString()!;
                    var day = DateOnly.ParseExact(key + "-01", "yyyy-MM-dd", Inv);
                    Assert.True(day.AddMonths(1).AddDays(-1) <= Cut);
                    Assert.True(verified.Add(key));
                }
                months.Add(entry.Name, verified);
            }
            ctx = ctx with { IncomeMonths = months, IncomeUnavailable = null };
        }
        var db = new FirestoreDbBuilder { ProjectId = "demo-cnt-returns", EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly }.Build();
        var repo = new FirestorePortfolioRepository(db, releases: releases);
        var user = db.Collection("users").Document(uid);
        var ct = CancellationToken.None;
        var payloadRows = JsonSerializer.Deserialize<List<AddTransactionRequest>>(File.ReadAllText(Path.Combine(work, "inv14-import.json")), JsonSerializerOptions.Web)!;
        Assert.Equal(raw.Count, payloadRows.Count);
        for (int n = 0; n < raw.Count; n++)
        {
            var dto = payloadRows[n]; var original = txs[n];
            Assert.True(dto.Date == original.Date && dto.Ticker == original.Ticker && dto.Quantity == original.Quantity &&
                dto.Type == original.Type && dto.Currency == original.Currency && dto.EventFactor == original.EventFactor &&
                Math.Abs(dto.TotalBrl - original.TotalBrl) < 0.000001 && dto.YieldCurve?.RateValue == original.YieldCurve?.RateValue,
                $"Divergência na linha {n + 1}");
        }
        var importer = new ImportBatchUseCase(repo, repo, repo, releases: releases);
        var index = 0;
        watch.Restart();
        foreach (var chunk in payloadRows.Chunk(400))
        {
            var batch = new ImportBatch(1, payloadRows.Count, index, index, chunk.Select((x, k) => new ImportLine(index * 400 + k + 1, "distinct", x)).ToList());
            var receipt = await importer.ExecuteAsync(uid, "audit14", batch, ct);
            Assert.Equal(chunk.Length, receipt.Imported);
            Assert.Equal(receipt, await importer.ExecuteAsync(uid, "audit14", batch, ct));
            index++;
        }
        var seedMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var basis = (await repo.ReadCompleteAsync(uid, ct)).RequireComplete(uid);
        var readMs = watch.ElapsedMilliseconds;
        string Fiscal() => JsonSerializer.Serialize(Enumerable.Range(2020, 7)
            .Select(year => TaxReport.Build(basis, uid, year, Cut)));
        var beforeFx = Fiscal();
        if (releases.Archive is { } archive)
        {
            var rightsH = archive.Project(basis.Transactions, Cut);
            Assert.Empty(archive.Project([], Cut));
            Assert.Equal(422, archive.Parcels.Length);
            var reference = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(work, "14-ledger-private.json")));
            var inventory = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(work, "14d-private.json")));
            var lines = inventory.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("line").GetInt32());
            var foreignChecks = reference.RootElement.GetProperty("rights").EnumerateArray()
                .Where(e => e.GetProperty("state").GetString() == "reconstructed").ToArray();
            Assert.Equal(92, foreignChecks.Length);
            foreach (var check in foreignChecks)
            {
                var line = lines[check.GetProperty("line").GetInt32()];
                var detail = check.GetProperty("detail");
                var projection = Assert.Single(rightsH, x => x.Ticker == line.GetProperty("ticker").GetString()
                    && x.Pay == DateOnly.Parse(line.GetProperty("payment").GetString()!, Inv)
                    && x.EligibilityDay == DateOnly.Parse(detail.GetProperty("ex").GetString()!, Inv));
                Assert.Equal(decimal.Parse(detail.GetProperty("grossUsd").GetString()!, NumberStyles.Float, Inv), projection.EstimatedGross);
            }
            Assert.Equal(3, archive.Transitions.Length);
            Assert.Contains(archive.Parcels, p => p.Ticker == "IRIM15" && p.Isin == "BRIRIMR05M15");
            Assert.All(rightsH.Where(x => x.Status != "estimated"), x => Assert.Null(x.EstimatedGross));
            Assert.Equal(beforeFx, Fiscal());
            File.WriteAllText(Path.Combine(work, "14-api-h.json"), JsonSerializer.Serialize(new
            {
                version = releases.Versions.Instruments,
                archive.Parent,
                parcels = archive.Parcels.Length,
                foreign = archive.Foreign.Length,
                states = rightsH.GroupBy(x => x.Currency + "_" + x.Status)
                    .ToDictionary(g => g.Key, g => g.Count())
            }));
        }
        Assert.Equal(1682, basis.Transactions.Count);
        Assert.Equal(8, basis.Transactions.Count(x => x.Group == "Conversão"));
        Assert.Equal(1682, basis.Transactions.Select(x => x.ExternalId).Distinct().Count());
        var imported = basis.Transactions.ToDictionary(x => x.ExternalId!);
        foreach (var original in txs.Where(x => x.Currency == "USD"))
        {
            var restored = imported[original.ExternalId!];
            Assert.Equal(original.Currency, restored.Currency);
            Assert.Equal(original.UnitPrice, restored.UnitPrice);
            Assert.Equal(original.TotalBrl, restored.TotalBrl);
        }
        Assert.Equal(1091, basis.Transactions.Count(x => x.YieldCurve != null));
        var times = new List<double>();
        var allocations = new List<long>();
        List<PortfolioAsset> assets = [];
        PortfolioConsolidatedSummary summary = null!;
        for (int i = 0; i < 6; i++)
        {
            var mem = GC.GetAllocatedBytesForCurrentThread();
            watch.Restart();
            assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, uid, basis.Transactions, null, ctx);
            summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, basis.Transactions, assets, Cut, ctx);
            if (i > 0) { times.Add(watch.Elapsed.TotalMilliseconds); allocations.Add(GC.GetAllocatedBytesForCurrentThread() - mem); }
        }
        if (releases.Versions.Dividends is { } release)
        {
            Assert.Equal(Environment.GetEnvironmentVariable("INV14_HASH"), release);
            summary = summary with { DividendRelease = release };
        }
        Assert.Equal(beforeFx, Fiscal());
        var report = summary.Returns!;
        var scope = Assert.IsType<ManagementScope>(report.ManagementScope);
        Assert.True(scope.ManagementOnly);
        Assert.Equal("portfolio_ex_rdb", scope.Scope);
        var managementMonths = scope.Months;
        Assert.Equal(82, managementMonths.Count);
        Assert.Equal(report.Portfolio.Points.Select(point => point.Input.Month), managementMonths.Select(month => month.Month));
        var scopeMembers = report.Instruments.SelectMany(series => series.Points.Select(point => (
            point.Input.Month, IsRdb: string.Equals(series.Key, "RDB", StringComparison.OrdinalIgnoreCase) ||
                series.Key.StartsWith("RDB-", StringComparison.OrdinalIgnoreCase)))).ToLookup(row => row.Month);
        decimal? accumulated = 0m;
        var linkedEstimate = false;
        for (var i = 0; i < managementMonths.Count; ++i)
        {
            var m = managementMonths[i];
            Assert.Equal(new DateOnly(2020, 3, 1).AddMonths(i).ToString("yyyy-MM", Inv), m.Month);
            Assert.Equal(scopeMembers[m.Month].Count(row => row.IsRdb), m.DeferredRdb);
            Assert.Equal(scopeMembers[m.Month].Count(row => !row.IsRdb), m.Instruments);
            Assert.Equal(m.Month == Cut.ToString("yyyy-MM", Inv), m.Provisional);
            Assert.Equal(m.CommonCdiPct.HasValue, m.CommonPortfolioPct.HasValue);
            Assert.True(m.ReturnPct.HasValue || m.CommonPortfolioPct == null);
            Assert.All(m.Estimates.Values.Concat(m.Blockers.Values), count => Assert.True(count > 0));
            Assert.Equal(m.ReturnPct.HasValue, m.Blockers.Count == 0);
            Assert.Equal(m.ReturnPct == null ? "unavailable" : m.Estimates.Count == 0 ? "verified" : "estimated", m.Quality);
            accumulated = accumulated == null || m.ReturnPct == null
                ? null : accumulated + m.ReturnPct + accumulated * m.ReturnPct / 100m;
            Assert.Equal(accumulated.HasValue, m.LinkedPct.HasValue);
            linkedEstimate |= m.Quality == "estimated";
            Assert.Equal(accumulated == null ? "unavailable" : linkedEstimate ? "estimated" : "verified", m.LinkedQuality);
            if (accumulated.HasValue)
                Assert.True(Math.Abs(accumulated.Value - m.LinkedPct!.Value) < 0.000000000001m, $"Invalid chain at {m.Month}");
        }
        var scopeJson = JsonSerializer.SerializeToElement(report.ManagementScope, JsonSerializerOptions.Web);
        if (Environment.GetEnvironmentVariable("INV24_REQUIRE_FULL_SCOPE") == "1")
        {
            Assert.All(managementMonths, month =>
            {
                Assert.True(month.ReturnPct.HasValue && month.LinkedPct.HasValue, month.Month);
                Assert.Empty(month.Blockers);
            });
            Assert.Contains(managementMonths, month => month.DeferredRdb > 0);
        }
        var partialReport = ManagementComparison.Build(report);
        Assert.Equal(report.Revision, partialReport.Revision);
        Assert.Equal(report.Portfolio.Points.Count(p => !p.ReturnPct.HasValue), partialReport.Months.Count);
        Assert.All(partialReport.Months, month =>
        {
            Assert.Equal(month.Included > 0, month.SubsetReturnPct.HasValue);
            Assert.Equal(month.Excluded, month.ExclusionReasons.Values.Sum());
            Assert.True(month.Estimated <= month.Included);
        });
        File.WriteAllText(Path.Combine(work, "24-partial-summary.json"), JsonSerializer.Serialize(new
        {
            months = partialReport.Months.Count,
            usable = partialReport.Months.Count(x => x.SubsetReturnPct.HasValue),
            estimated = partialReport.Months.Count(x => x.Estimated > 0),
            included = partialReport.Months.Sum(x => x.Included),
            excluded = partialReport.Months.Sum(x => x.Excluded),
            reasons = partialReport.Months.SelectMany(x => x.ExclusionReasons)
                .GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.Sum(p => p.Value))
        }));
        if (Environment.GetEnvironmentVariable("INV14_PTAX") == "1")
        {
            using var file = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(work, "market14", "ptax-cost.json")));
            var rates = file.RootElement.GetProperty("value").EnumerateArray().GroupBy(
                x => DateOnly.ParseExact(x.GetProperty("dataHoraCotacao").GetString()![..10], "yyyy-MM-dd", Inv),
                x => x.GetProperty("cotacaoVenda").GetDecimal()).ToDictionary(g => g.Key, g => g.Distinct().Single());
            var estimates = new List<TradeFxEstimate>();
            var scenario = basis.Transactions.Select(t =>
            {
                if (t.Currency != "USD" || t.Type is not ("Compra" or "Venda") ||
                    t.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) != true) return t;
                var estimate = TradeFxEstimate.Calculate(DateOnly.Parse(t.Date, Inv), (decimal)t.TotalBrl, rates);
                estimates.Add(estimate);
                return t;
            }).ToList();
            var holdings = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, uid, scenario, null, ctx);
            var simulated = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, scenario, holdings, Cut, ctx).Returns!;
            Assert.Equal(87, estimates.Count);
            Assert.Equal(report.Revision, simulated.Revision);
            var fxRows = report.Instruments.SelectMany(s => s.Points)
                .SelectMany(p => p.Input.FxEvidence?.Split(';') ?? []).ToArray();
            Assert.Equal(87, fxRows.Length);
            foreach (var row in fxRows)
            {
                var parts = row.Split('|');
                var day = DateOnly.ParseExact(parts[1], "yyyy-MM-dd", Inv);
                Assert.Equal(rates[day], decimal.Parse(parts[2], Inv));
            }
            Assert.Single(fxRows, x => x.StartsWith("2026-05-01|2026-04-30|"));
            Assert.Equal(82, simulated.Portfolio.Points.Count);
            File.WriteAllText(Path.Combine(work, "14-ptax-scenario.json"), JsonSerializer.Serialize(new
            {
                source = TradeFxEstimate.Source,
                estimated = estimates.Count(e => e.EstimatedBrl != null),
                missing = estimates.Count(e => e.EstimatedBrl == null),
                baseline = report.Revision,
                portfolio = simulated.Portfolio.Points.GroupBy(x => x.Gap ?? "available").ToDictionary(x => x.Key, x => x.Count()),
                instrument = simulated.Instruments.SelectMany(i => i.Points).GroupBy(x => x.Gap ?? "available").ToDictionary(x => x.Key, x => x.Count())
            }));
        }
        var fullIncome = PortfolioProfitabilityEngine.BuildDividendsConsolidatedSummary(basis.Transactions, assets, Cut, ctx, int.MaxValue);
        var again = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, basis.Transactions, assets, Cut, ctx, report);
        Assert.Equal(report.Revision, again.Returns!.Revision);
        Assert.True(JsonElement.DeepEquals(scopeJson, JsonSerializer.SerializeToElement(again.Returns.ManagementScope, JsonSerializerOptions.Web)));
        watch.Restart();
        await repo.CommitAsync(basis, [], null, assets, summary, ct);
        var commitMs = watch.ElapsedMilliseconds;
        watch.Restart();
        var stored = (await repo.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(releases);
        var reloadMs = watch.ElapsedMilliseconds;
        Assert.Equal(report.Revision, stored.ConsolidatedSummary!.Returns!.Revision);
        Assert.True(JsonElement.DeepEquals(scopeJson, JsonSerializer.SerializeToElement(stored.ConsolidatedSummary.Returns.ManagementScope, JsonSerializerOptions.Web)));
        Assert.Equal(1682, stored.Transactions.Count);
        if (releases.Versions.Dividends != null)
        {
            Assert.Equal(releases.Versions.Dividends, stored.ConsolidatedSummary.DividendRelease);
            var stale = stored with { ConsolidatedSummary = stored.ConsolidatedSummary with { DividendRelease = "prior" } };
            Assert.Throws<PortfolioConflictException>(() => stale.RequireCurrent(releases));
            var ledger = await new MarketEvidenceReader(new InMemorySharedMarketRepository(), new EmptyMarkets(), releases)
                .ReadMarketAsync(stored, ct);
            Assert.NotEmpty(ledger.IncomeUnavailable!);
            Assert.NotEmpty(ledger.CorporateDividendsByTicker!);
            Assert.Contains(ledger.CorporateDividendsByTicker!.Values.SelectMany(x => x), x => x.Source == "cvm-ipe");
        }
        var doc = await user.Collection("consolidated").Document("summary").GetSnapshotAsync();
        Assert.False(doc.ContainsField("returnsV1"));
        var separate = await user.Collection("consolidated").Document("returns").GetSnapshotAsync();
        Assert.True(separate.ContainsField("returnsV1"));
        Assert.Equal(doc.UpdateTime, separate.UpdateTime);
        var separateBytes = JsonSerializer.SerializeToUtf8Bytes(separate.ToDictionary()).Length;
        var summaryBytes = JsonSerializer.SerializeToUtf8Bytes(doc.ToDictionary()).Length;
        var packed = FirestorePortfolioRepository.PackReturns(report).Length;
        var instruments = report.Instruments.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        WriteComparison(work, report, fullIncome, payments, sources);
        var checks = new List<object>();

        var rights = new List<object>();
        var withdrawals = new List<object>();
        var details = new List<object>();
        var privateRows = new List<object>();
        int seq = 0;
        foreach (var series in instruments)
        {
            var key = series.Key;
            var id = $"I{++seq:D3}";
            var group = txs.Where(t => t.Ticker == key).ToList();
            var cls = group[0].AssetClass;
            var ordered = basis.Transactions.Where(x => x.Ticker == key).OrderBy(x => x.Date, StringComparer.Ordinal)
                .ThenBy(x => x.Type == "Compra" ? 0 : x.Type == "Venda" ? 2 : 1).ThenBy(x => x.ExternalId, StringComparer.Ordinal).ToList();
            foreach (var payment in distributions.Where(r => r["ticker"].Trim().ToUpperInvariant() == key))
            {
                var record = DateOnly.ParseExact(payment["data_com"], "yyyy-MM-dd", Inv);
                var eligible = PortfolioProfitabilityEngine.ComputeQuantityUpToDate(ordered, record);
                var displayOnly = Math.Round(eligible, 2) == Num(payment["quantidade"]);
                var same = Math.Abs(eligible - Num(payment["quantidade"])) < 0.000001;
                var date = payment["data_pagamento"];
                var status = payment["status"];
                var kind = payment["tipo"];
                rights.Add(new { id, recordMonth = payment["data_com"][..7], month = date[..7], kind, status, same, displayOnly });
                details.Add(new { id, key, record, date, kind, status, eligible, reported = payment["quantidade"], gross = payment["valor_bruto"], net = payment["valor_liquido"], same });
            }
            if (cls == "Renda Fixa")
            {
                var trace = new List<WithdrawalCheck>();
                var metrics = FixedIncomeYieldEngine.ComputeDetailedAccrual(ordered, ordered[0].YieldCurve!, Cut, historicalDailyCdiPct: cdi, onWithdrawal: trace.Add);
                Assert.Equal(ordered.Count(x => x.Type == "Venda"), trace.Count);
                Assert.Equal(metrics.UnmatchedWithdrawalBrl, Math.Round(trace.Sum(x => x.Unmatched), 2));
                var byId = ordered.ToDictionary(x => x.Id);
                foreach (var x in trace)
                {
                    withdrawals.Add(new { id, month = x.Date.ToString("yyyy-MM", Inv), aboveCent = x.Unmatched > 0.01, uncovered = x.Unmatched > 0 });
                    details.Add(new { id, key, externalId = byId[x.TransactionId].ExternalId, x.Date, x.Requested, x.Covered, x.PrincipalReleased, x.Unmatched });
                }
            }
            var position = expected.SingleOrDefault(p => p["ticker"].Trim().ToUpperInvariant() == key);
            var asset = assets.SingleOrDefault(a => a.Ticker == key);
            var last = series.Points.LastOrDefault();
            var matched = last?.Input.Month == "2026-12";
            var priceSeries = (cls == "Tesouro Direto" ? pu.MonthlyHistory : closes).GetValueOrDefault(key);
            var r = matched ? last!.LinkedPct : null;
            var ret = position?["rentabilidade_percentual"];
            var comparison = r == null ? "no_chain" : string.IsNullOrEmpty(ret) ? "no_reference" : "method_not_verified";
            var quantity = position == null ? "outside" : cls is "Renda Fixa" or "Outros" ? "not_units" :
                asset == null ? "missing" : string.IsNullOrWhiteSpace(position["quantidade"]) ? "no_reference" :
                Math.Abs(asset.Quantity - Num(position["quantidade"])) < 0.000001 ? "same" : "different";
            var value = matched ? last!.Input.Balance : null;
            var balance = position == null ? "outside" : value == null ? "no_close" :
                Math.Abs((double)value - Num(position["saldo_brl"])) <= 0.010001 ? "same" : "different";
            var points = series.Points;
            var row = new
            {
                id,
                cls,
                curve = group.First().YieldCurve?.RateValue,
                buy = group.Count(t => t.Type == "Compra"),
                sale = group.Count(t => t.Type == "Venda"),
                conversion = group.Count(t => t.Group == "Conversão"),
                lines = group.Count,
                open = position != null,
                engine = asset != null,
                quantity,
                balance,
                comparison,
                points = points.Count,
                quotes = points.Count(p => priceSeries?.ContainsKey(p.Input.Month) == true),
                valued = points.Count(p => p.Input.Balance != null),
                rates = points.Count(p => p.ReturnPct != null),
                gap = matched ? last!.Gap : "no_current_point",
                start = points.FirstOrDefault()?.Input.Month,
                last = last?.Input.Month,
                observations = points.Select(p => new { month = p.Input.Month, source = p.Input.Source, gap = p.Gap, rate = p.ReturnPct != null, hasPrice = priceSeries?.ContainsKey(p.Input.Month) == true }),
                missing = points.Where(p => p.Input.Balance == null).Select(p => p.Input.Month).ToList()
            };
            Assert.DoesNotContain(quantity, new[] { "different", "missing" });
            checks.Add(row);
            privateRows.Add(new
            {
                key,
                row,
                exportQuantity = position?["quantidade"],
                engineQuantity = asset?.Quantity,
                exportBrl = position?["saldo_brl"],
                engineBrl = value,
                referencePct = ret,
                enginePct = r
            });
        }
        var orphanCount = expected.Count(x => !symbols.Contains(x["ticker"].Trim().ToUpperInvariant()));
        Assert.Equal(0, orphanCount);
        Assert.Equal(expected.Count, assets.Count);

        Assert.All(expected, pos => Assert.Contains(assets, x => x.Ticker == pos["ticker"].Trim().ToUpperInvariant()));
        var cuts = report.Portfolio.Points;
        Assert.Equal(82, cuts.Count);
        Assert.All(cuts.Where(x => x.ReturnPct == null), x => Assert.Null(x.CommonPortfolioPct));
        var snapshotBytes = JsonSerializer.SerializeToUtf8Bytes(stored, JsonSerializerOptions.Web).Length;
        Assert.Equal(distributions.Count, rights.Count);
        Assert.Equal(595, withdrawals.Count);
        File.WriteAllText(Path.Combine(work, "inv14-p0-private.json"), JsonSerializer.Serialize(details));
        var stats = new
        {
            rights,
            withdrawals,
            incomeChecks,
            monthly = cuts.Select(x => new { month = x.Input.Month, balance = x.Input.Balance != null, cdi = x.Input.CdiPct != null, rate = x.ReturnPct != null, common = x.CommonPortfolioPct != null, gap = x.Gap }),
            sourceMs,
            cdiDays = cdi.Count,
            fxMonths = fx.Count,
            seedMs,
            readMs,
            commitMs,
            reloadMs,
            times,
            allocations,
            summaryBytes,
            separateBytes,
            packed,
            snapshotBytes,
            assets = assets.Count,
            orphanCount,
            months = cuts.Count,
            balances = cuts.Count(x => x.Input.Balance != null),
            returns = cuts.Count(x => x.ReturnPct != null),
            cdi = cuts.Count(x => x.Input.CdiPct != null),
            common = cuts.Count(x => x.CommonPortfolioPct != null),
            checks
        };
        File.WriteAllText(Path.Combine(work, "inv14-aggregate.json"), JsonSerializer.Serialize(stats));
        if (Environment.GetEnvironmentVariable("INV14_PRIVATE") is { } local)
            File.WriteAllText(local, JsonSerializer.Serialize(privateRows));
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            b.UseSetting("Security:AllowedEmails", uid);
            b.ConfigureTestServices(s => s.AddSingleton<CompreiNoTopo.Infrastructure.Auth.IAccountStatus, ActiveAccount>().AddSingleton(repo).AddSingleton<ITreasuryPriceProvider>(new EmptyMarkets(dailyPtax)));
        });
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 18615));
        using var client = host.CreateClient();
        var token = AdminDividendHttpTests.MintToken(uid, false);
        var url = "http://127.0.0.1:18615/api/v1/portfolio";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (releases.Archive != null)
        {
            using var http = await client.GetAsync(url + "/income-evidence");
            http.EnsureSuccessStatusCode();
            Assert.True(http.Headers.CacheControl!.NoStore);
            using var evidenceDoc = JsonDocument.Parse(await http.Content.ReadAsStringAsync());
            var root = evidenceDoc.RootElement;
            Assert.True(root.GetProperty("managementOnly").GetBoolean());
            if (releases.Versions.Equities != null)
            {
                var gross = root.GetProperty("estimatedGrossMonths").EnumerateArray().ToArray();
                Assert.NotEmpty(gross);
                Assert.Equal(gross.Length, gross.DistinctBy(x => (x.GetProperty("ticker").GetString(), x.GetProperty("month").GetString())).Count());
                Assert.All(gross, x => Assert.True(x.GetProperty("grossBrl").GetDecimal() > 0));
                Assert.Contains(report.Instruments.SelectMany(s => s.Points), x => x.Input.Estimate == "equity_income" && x.Quality == "estimated");
            }
            var liquidation = Assert.Single(root.GetProperty("liquidations").EnumerateArray());
            Assert.False(liquidation.GetProperty("fiscalCostConfirmed").GetBoolean());
            Assert.False(liquidation.GetProperty("fractionCreditConfirmed").GetBoolean());
            Assert.Equal("2026-01-14", liquidation.GetProperty("fractionPaymentDay").GetString());
            Assert.Equal(decimal.Round(liquidation.GetProperty("fraction").GetDecimal() * 67.9790661m, 2, MidpointRounding.AwayFromZero),
                liquidation.GetProperty("estimatedFractionBrl").GetDecimal());
            Assert.Equal(78.09312078m, liquidation.GetProperty("totalPerUnit").GetDecimal());
            var rows = root.GetProperty("contributions").EnumerateArray().ToArray();
            if (releases.Versions.Months != null)
            {
                var late = Assert.Single(rows, r => r.GetProperty("ticker").GetString() == "BTI" && r.GetProperty("pay").GetString() == "2021-05-17");
                Assert.Equal("no_monthly_position", late.GetProperty("basisGap").GetString());
                Assert.True(late.GetProperty("grossBrl").GetDecimal() > 0);
                Assert.Equal(JsonValueKind.Null, late.GetProperty("percentagePoints").ValueKind);
            }
            Assert.Equal(91, rows.Count(x => x.GetProperty("fxDay").ValueKind == JsonValueKind.String));
            Assert.Contains(root.GetProperty("evidence").EnumerateArray(), x => x.GetProperty("ticker").GetString() == "IRIM15" && x.GetProperty("status").GetString() == "estimated");
            File.WriteAllText(Path.Combine(work, "14-http.json"), JsonSerializer.Serialize(new
            {
                grossMonths = releases.Versions.Equities == null ? 0 : root.GetProperty("estimatedGrossMonths").GetArrayLength(),
                priceVersion = releases.Versions.Prices,
                gaps = rows.Where(x => x.GetProperty("percentagePoints").ValueKind != JsonValueKind.Number)
                    .GroupBy(x => x.GetProperty("basisGap").GetString()!).ToDictionary(g => g.Key, g => g.Count()),
                evidence = root.GetProperty("evidence").GetArrayLength(),
                contributions = rows.Length,
                states = root.GetProperty("evidence").EnumerateArray().GroupBy(x => x.GetProperty("status").GetString()!).ToDictionary(g => g.Key, g => g.Count()),
                brl = rows.Count(r => r.GetProperty("grossBrl").ValueKind == JsonValueKind.Number),
                points = rows.Count(r => r.GetProperty("percentagePoints").ValueKind == JsonValueKind.Number)
            }));
        }
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(1682, payload.RootElement.GetProperty("transactions").GetArrayLength());
        Assert.Equal(report.Revision, payload.RootElement.GetProperty("consolidatedSummary").GetProperty("returns").GetProperty("revision").GetString());
        Assert.True(JsonElement.DeepEquals(scopeJson, payload.RootElement.GetProperty("consolidatedSummary")
            .GetProperty("returns").GetProperty("managementScope")));
        File.WriteAllText(Path.Combine(work, "24-management-summary.json"), JsonSerializer.Serialize(new
        {
            months = managementMonths.Count,
            available = managementMonths.Count(m => m.ReturnPct.HasValue),
            linked = managementMonths.Count(m => m.LinkedPct.HasValue),
            commonCdi = managementMonths.Count(m => m.CommonCdiPct.HasValue),
            provisional = managementMonths.Count(m => m.Provisional),
            deferredRdb = managementMonths.Sum(m => m.DeferredRdb),
            instrumentMonths = managementMonths.Sum(m => m.Instruments),
            quality = managementMonths.GroupBy(m => m.Quality).ToDictionary(g => g.Key, g => g.Count()),
            estimates = managementMonths.SelectMany(m => m.Estimates).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Sum(e => e.Value)),
            blockers = managementMonths.SelectMany(m => m.Blockers).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Sum(e => e.Value)),
            unavailable = managementMonths.Where(m => !m.ReturnPct.HasValue).Select(m => new { m.Month, m.Blockers })
        }));
        if (Environment.GetEnvironmentVariable("INV14_UI") == "1")
        {
            var path = Path.Combine(work, "inv14-session.json");
            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(new { INV14_SESSION = token }));
                for (int i = 0; i < 360 && File.Exists(path); i++) await Task.Delay(1000);
            }
            finally { File.Delete(path); }
        }
        if (releases.Versions.Dividends != null)
        {
            await new ReconcilePortfolioUseCase(repo, repo, repo, null, new EmptyMarkets(), releases: releases).ExecuteAsync(uid, ct);
            var rebuilt = (await repo.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(releases);
            Assert.Equal(releases.Versions.Dividends, rebuilt.ConsolidatedSummary!.DividendRelease);
            Assert.NotEmpty(rebuilt.ConsolidatedSummary.DividendsSummary!.IncomeBook!.Rights);
            File.WriteAllText(Path.Combine(work, "inv14-reconciliation.json"), JsonSerializer.Serialize(new
            {
                release = rebuilt.ConsolidatedSummary.DividendRelease,
                estimatedAssets = rebuilt.ConsolidatedSummary.Returns?.Instruments.SelectMany(s => s.Points).Count(p => p.Input.Estimate == "distribution" && p.ReturnPct != null),
                estimatedClasses = rebuilt.ConsolidatedSummary.Returns?.Classes.SelectMany(s => s.Points).Count(p => p.Input.Estimate == "distribution" && p.ReturnPct != null),
                readRevision = report.Revision,
                rebuiltRevision = rebuilt.ConsolidatedSummary.Returns?.Revision
            }));
        }
    }
    sealed class UntilCut(TextReader input) : TextReader
    {
        public override string? ReadLine()
        {
            while (input.ReadLine() is { } line)
                if (!line.StartsWith("01", StringComparison.Ordinal) || line.Length < 10 || string.CompareOrdinal(line, 2, "20261220", 0, 8) <= 0) return line;
            return null;
        }
    }

    sealed class EmptyMarkets(IReadOnlyDictionary<DateOnly, double>? rates = null) : OfflineQuoteProvider, ITreasuryPriceProvider
    {
        static Task<IReadOnlyDictionary<TKey, TValue>> Empty<TKey, TValue>() where TKey : notnull =>
            Task.FromResult<IReadOnlyDictionary<TKey, TValue>>(new Dictionary<TKey, TValue>());
        public Task<IReadOnlyDictionary<DateOnly, double>> GetHistoricalDailyCdiPctAsync(CancellationToken ct) => Empty<DateOnly, double>();
        public Task<IReadOnlyDictionary<(int Year, int Month), double>> GetHistoricalMonthlyIpcaPctAsync(CancellationToken ct) => Empty<(int, int), double>();
        public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetHistoricalMonthlyTreasuryPuAsync(CancellationToken ct) =>
            Empty<string, IReadOnlyDictionary<string, double>>();
        public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>> GetDailyTreasuryPuAsync(IReadOnlyCollection<string> tickers, CancellationToken ct) =>
            Empty<string, IReadOnlyDictionary<DateOnly, double>>();
        public Task<IReadOnlyDictionary<string, double>> GetHistoricalMonthlyPtaxUsdBrlAsync(CancellationToken ct) => Empty<string, double>();
        public Task<IReadOnlyDictionary<DateOnly, double>> GetDailyPtaxSalesAsync(CancellationToken ct) => Task.FromResult(rates ?? new Dictionary<DateOnly, double>());
        public Task<IReadOnlyDictionary<string, double>> GetSecondaryMarketUnitPricesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());
        public Task<(double CdiAnnualPct, double IpcaAnnualPct)> GetReferenceRatesAsync(CancellationToken ct) => Task.FromResult((0d, 0d));
    }
}
