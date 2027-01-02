using CompreiNoTopo.Tests.Analytics;
using CompreiNoTopo.Tests.Settings;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Api.Contracts;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using MarketReading = CompreiNoTopo.Application.UseCases.Market.MarketReading;

namespace CompreiNoTopo.Tests.Infrastructure;

/// The step of brapi in the job of the fundamentals, from the request to the answer and to the report.
public sealed class BrapiIndicatorJobTests
{
    /// Sixty of each: a page of two hundred would be one, so the pages here are of thirty.
    private sealed class Sources : HttpMessageHandler, IHttpClientFactory
    {
        public readonly ConcurrentQueue<string> Asked = [];
        public string? Refused;
        /// The pages answer nothing, as when they are turned off.
        public bool WithoutPages;
        public string PageCnpj = "";
        public HttpClient CreateClient(string name) => new(this, false);
        public int Count(string part) => Asked.Count(u => u.Contains(part, StringComparison.Ordinal));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Asked.Enqueue(uri.Host + uri.PathAndQuery);
            var body = Refused is { } route && uri.PathAndQuery.Contains(route, StringComparison.Ordinal) ? null : uri.Host switch
            {
                "brapi.dev" => Provider(uri),
                "www.fundamentus.com.br" => Table(uri.AbsolutePath.Contains("fii")),
                "investidor10.com.br" => WithoutPages ? null : Page(uri) + PageCnpj,
                _ => null
            };
            return Task.FromResult(body is null ? new HttpResponseMessage(HttpStatusCode.BadRequest) : new() { Content = new StringContent(body) });
        }

        private static string? Provider(Uri uri)
        {
            var fund = uri.AbsolutePath == "/api/v2/funds/screener";
            if (fund || uri.AbsolutePath == "/api/v2/stocks/screener")
            {
                var page = int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"]!);
                var rows = Enumerable.Range(10 + 30 * (page - 1), 30).Select(i => fund
                    ? $$$"""{"symbol":"FUND{{{i}}}","name":"Fund","subType":"fii","fund":{"cnpj":null},"metrics":{"priceToNav":1.5,"dividendYield":0.08,"navPerShare":10}}"""
                    : $$$"""{"symbol":"TEST{{{i}}}","name":"Share","subType":"stock","metrics":{"trailingPE":10,"priceToBook":1.5,"returnOnEquity":0.07,"dividendYield":null}}""");
                return $$$"""{"results":[{{{string.Join(',', rows)}}}],"pagination":{"page":{{{page}}},"limit":200,"totalItems":60,"totalPages":2,"hasNextPage":{{{(page < 2 ? "true" : "false")}}}}}""";
            }
            return uri.AbsolutePath switch
            {
                "/api/v2/stocks/financial-data" => """{"results":[{"requestedSymbol":"TEST12","symbol":"TEST12","changed":false,"data":{"returnOnInvestedCapital":0.14}}]}""",
                "/api/v2/stocks/profile" => """{"results":[{"requestedSymbol":"TEST12","symbol":"TEST12","changed":false,"data":{"cnpj":"11222333000181"}}]}""",
                "/api/v2/fii/properties" => """{"fiis":[{"symbol":"FUND12","referenceDate":"2026-09-30","summary":{"count":3,"vacancyRate":0.025}}]}""",
                _ => null
            };
        }

        private static string Table(bool fund)
        {
            var names = (fund ? "Dividend Yield|FFO Yield|Vacância Média" : "P/L|ROE|Div.Yield|EV/EBITDA|ROIC").Split('|');
            return "<tr><th>Papel</th><th>Cotação</th><th>P/VP</th>" + string.Concat(names.Select(n => $"<th>{n}</th>")) + "</tr>" +
                string.Concat(Enumerable.Range(10, 55).Select(i => $"<tr><td>{(fund ? "FUND" : "TEST")}{i}</td><td>12</td><td>1,5</td>" +
                    string.Concat(names.Select(n => n is "P/L" or "EV/EBITDA" ? "<td>20,00</td>" : "<td>7%</td>")) + "</tr>"));
        }

        private static string Page(Uri uri)
        {
            var ticker = uri.AbsolutePath.TrimEnd('/').Split('/').Last().ToUpperInvariant();
            return $"<h1>{ticker}</h1><h2>Synthetic</h2> P/VP 3,00 LPA 9,99 ";
        }
    }

    private sealed class Funds : IRealEstateFundReader
    {
        public readonly ConcurrentQueue<string> Asked = [];
        public bool Broken;
        public Task<SourceReading<FiiReading>> ReadAsync(string ticker, CancellationToken ct)
        {
            Asked.Enqueue(ticker);
            if (Broken) throw new HttpRequestException();
            return Task.FromResult<SourceReading<FiiReading>>(new FiiReading(ticker, null, null, null, null, null, "brapi", DateTime.UtcNow.ToString("O"), [],
                new("2026-12-30", null, null, null, 9.9, null, null, null), [], null, [], [], null));
        }
    }

    private sealed class Job : IDisposable
    {
        public readonly FirestoreDb Db;
        public readonly Sources Sources = new();
        public readonly FirestoreDbFactory Factory;
        public readonly JobReservations Jobs;
        /// The declared month is not the one of the stored report, which does not matter to it.
        private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Market:OfficialOwners"] = "owner",
            ["Fundamentals:ManagerReports:FUND12:Cnpj"] = "11.222.333/0001-81",
            ["Fundamentals:ManagerReports:FUND12:Month"] = DateTime.UtcNow.AddMonths(-1).ToString("yyyy-MM"),
            ["Fundamentals:ManagerReports:FUND12:VacancyPct"] = "1.1",
            ["Fundamentals:ManagerReports:FUND12:Document"] = "https://example.com/report"
        }).Build();
        public readonly Funds Readings = new();
        public readonly RecordedEvents Events = new();
        private readonly List<MemoryCache> _caches = [];
        public readonly LiveSettings Live = new();

        public Job()
        {
            Assert.Equal("127.0.0.1:18631", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
            Db = new FirestoreDbBuilder
            {
                ProjectId = "demo-brapi-" + Guid.NewGuid().ToString("N")[..8],
                EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
            }.Build();
            Factory = new(Db);
            Jobs = new(Factory, _config);
        }

        /// As another process would be: nothing in memory.
        public (FundamentalsWorker Tables, MarketEnrichment Market, PortfolioFundamentalsWorker Positions, OfficialMarketCollector Official) Start()
        {
            var cache = new MemoryCache(new MemoryCacheOptions());
            _caches.Add(cache);
            var brapi = new BrapiClient(Sources, new(cache), () => "test-key");
            var tables = new FundamentalsWorker(Factory, Sources, _config, Live.Settings, NullLogger<FundamentalsWorker>.Instance, brapi);
            var official = new OfficialMarketCollector(Factory, new BrazilDisclosures(Sources, cache), new EdgarDisclosures(Sources, _config, cache),
                new B3OfficialMarketDataService(Sources, cache), new TreasuryPriceService(Sources, cache, new DadosDeMercadoService(Sources, cache)),
                new MarketProxyService(Sources, cache), Sources, cache, _config, Live.Settings, NullLogger<OfficialMarketCollector>.Instance, PortfolioReleases.Empty, tables);
            var market = new MarketEnrichment(tables, Factory, Sources, cache, _config, Live.Settings, NullLogger<MarketEnrichment>.Instance, official, Readings);
            return (tables, market, new(new FirestorePortfolioRepository(Db), market, _config, Live.Settings, NullLogger<PortfolioFundamentalsWorker>.Instance, official, Jobs, events: Events), official);
        }

        /// The entry point of the route. Only what the fundamentals use is there.
        public MarketRoutines Routines()
        {
            var run = Start();
            return new(Jobs, _config, null!, null!, null!, null!, null!, null!, null!, Factory, null!,
                new PortfolioMaintenanceWorker(new FirestorePortfolioRepository(Db), _config, Jobs, NullLogger<PortfolioMaintenanceWorker>.Instance, Events),
                run.Tables, run.Positions, NullLogger<MarketRoutines>.Instance, PortfolioReleases.Empty, events: Events);
        }

        public Task Hold(string ticker, string category, CancellationToken ct) => Db.Document($"users/owner/assets/{ticker}").SetAsync(
            new Dictionary<string, object> { ["ownerId"] = "owner", ["ticker"] = ticker, ["assetClass"] = category, ["quantity"] = 1d }, cancellationToken: ct);

        /// As if the window of six hours had turned.
        public async Task NextCycle(CancellationToken ct)
        {
            await Db.Document("marketFundamentals/brapi-complements").DeleteAsync(cancellationToken: ct);
            foreach (var run in (await Db.Collection("jobRuns").GetSnapshotAsync(ct)).Documents) await run.Reference.DeleteAsync(cancellationToken: ct);
        }

        /// As if that much time had passed since the complement. The rest stays as it is.
        public async Task NextWindow(TimeSpan passed, CancellationToken ct)
        {
            var kept = Db.Document("marketFundamentals/brapi-complements");
            var rows = JsonNode.Parse((await kept.GetSnapshotAsync(ct)).GetValue<string>("json"))!;
            foreach (var (_, row) in rows["Rows"]!.AsObject())
            {
                if (row!["CnpjAt"] is { } at) row["CnpjAt"] = at.GetValue<DateTimeOffset>() - passed;
                row["CollectedAt"] = row["CollectedAt"]!.GetValue<DateTimeOffset>() - TimeSpan.FromHours(6);
            }
            await Db.Document("marketFundamentals/stock-TEST12").DeleteAsync(cancellationToken: ct);
            await kept.UpdateAsync("json", rows.ToJsonString(), cancellationToken: ct);
            foreach (var run in (await Db.Collection("jobRuns").GetSnapshotAsync(ct)).Documents) await run.Reference.DeleteAsync(cancellationToken: ct);
        }

        public void Dispose()
        {
            foreach (var cache in _caches) cache.Dispose();
            Sources.Dispose();
        }
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task EachRoutineOfTheFundamentalsIsOneEventWhateverItReserves()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var job = new Job();
        await job.Hold("TEST12", "Ações BR", ct);
        await job.Hold("FUND12", "FIIs", ct);
        Assert.NotNull(await job.Routines().Fundamentals(ct));
        Assert.True((await job.Db.Collection("jobRuns").GetSnapshotAsync(ct)).Count > 5);
        Assert.DoesNotContain("owner", job.Events.Everything);
        Assert.Equal(["server_job_completed portfolio_fundamentals ok", "server_job_completed sync_fundamentals ok"], job.Events.Take());

        // The same window again: every part has its receipt.
        Assert.NotNull(await job.Routines().Fundamentals(ct));
        Assert.Empty(job.Events.Sent);

        await job.NextCycle(ct);
        job.Sources.Refused = "/api/v2/stocks/screener";
        Assert.Null(await job.Routines().Fundamentals(ct));
        Assert.Contains("server_job_completed sync_fundamentals partial", job.Events.Take());
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task TheJobCollectsTheProviderServesItAndComparesThePages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var job = new Job();
        await job.Hold("TEST12", "Ações BR", ct);
        await job.Hold("FUND12", "FIIs", ct);
        var report = new FundamentalsComparisonReader(job.Factory);
        Assert.Equal("not_available", (await report.ReadAsync(ct)).Reason);

        var run = job.Start();
        Assert.True(await run.Tables.Collect(job.Jobs, ct));
        Assert.Equal((2, 0), await run.Positions.Sweep(ct));

        // The whole market in its pages, and one batch for what only the positions have.
        Assert.Equal(["brapi.dev/api/v2/stocks/screener?sortBy=symbol&sortOrder=asc&page=1&limit=200", "brapi.dev/api/v2/stocks/screener?sortBy=symbol&sortOrder=asc&page=2&limit=200",
            "brapi.dev/api/v2/funds/screener?assetType=fii&sortBy=symbol&sortOrder=asc&page=1&limit=200", "brapi.dev/api/v2/funds/screener?assetType=fii&sortBy=symbol&sortOrder=asc&page=2&limit=200"],
            job.Sources.Asked.Take(4));
        Assert.Equal(7, job.Sources.Count("brapi.dev"));
        Assert.Equal((1, 1), (job.Sources.Count("financial-data?symbols=TEST12"), job.Sources.Count("fii/properties?symbols=FUND12")));
        Assert.Equal(1, job.Sources.Count("stocks/profile?symbols=TEST12"));
        // The pages are still read.
        Assert.Equal((2, 2), (job.Sources.Count("fundamentus"), job.Sources.Count("investidor10")));
        string[] known = ["brapi.dev", "www.fundamentus.com.br", "investidor10.com.br"];
        Assert.Empty(job.Sources.Asked.Select(u => u.Split('/')[0]).Where(h => h.Contains("invest") || h.Contains("fundament")).Except(known));
        foreach (var page in new[] { "brapi-stocks", "brapi-fiis", "resultado", "fii_resultado", "stock-TEST12", "fii-FUND12" })
            Assert.True((await job.Db.Document("marketFundamentals/" + page).GetSnapshotAsync(ct)).Exists, page);

        // Read by a process that collected nothing.
        var asked = job.Sources.Asked.Count;
        var reader = job.Start().Market;
        var share = (await reader.Find("TEST12", null, ct))!;
        Assert.Equal(("Ações BR", 10, 7, 14), (share.AssetClass, share.Data.Pl, share.Data.RoePct, share.Data.RoicPct));
        Assert.Null(share.Data.EvEbitda); // 20 in a page
        Assert.Null(share.Data.Lpa); // 9.99 in another
        Assert.Null(share.Data.DividendYieldPct);
        Assert.Equal("brapi", Assert.Single(share.Sources).Source);
        Assert.All(share.Checks.Values, c => Assert.Equal(["brapi"], c.Values.Keys));
        Assert.Equal("brapi", new ConsolidatedFundamentalsResponse("TEST12", share, DateTimeOffset.UtcNow).Source);
        var fund = (await reader.Find("FUND12", null, ct))!;
        Assert.Equal(("FIIs", 1.5, 8, 2.5), (fund.AssetClass, fund.Data.Pvp, fund.Data.DividendYieldPct, fund.Data.VacancyPct));
        Assert.Null(fund.Data.FfoYieldPct); // 7 in a page
        // Out of the portfolio: from the screener, without what is asked by ticker.
        Assert.True((await reader.Find("TEST69", null, ct))!.Data is { Pl: 10, RoicPct: null });
        Assert.Null(await reader.Find("NONE3", null, ct));
        Assert.Equal(asked, job.Sources.Asked.Count);

        var compared = (await report.ReadAsync(ct)).Value!.Indicators.ToDictionary(i => i.Indicator);
        // 55 of the table are in the provider too.
        Assert.Equal((55, 50), (compared["pl"].Compared, compared["pl"].MedianDiffPct));
        Assert.Equal(55, compared["pl"].Above5Pct.Count);
        // 110 of the two tables, equal, and one page for each of the two positions, at the double.
        Assert.Equal((112, 0), (compared["pvp"].Compared, compared["pvp"].MedianDiffPct));
        Assert.Equal(["FUND12", "TEST12"], compared["pvp"].Above5Pct.Order());
        Assert.Equal((1, 50), (compared["roicPct"].Compared, compared["roicPct"].MedianDiffPct));
        Assert.Equal((1, 64.29), (compared["vacancyPct"].Compared, compared["vacancyPct"].MedianDiffPct));
        Assert.False(compared.ContainsKey("ffoYieldPct"));
        Assert.All(compared.Values, i => Assert.Equal((i.Since, i.Since), (DateTime.UtcNow.ToString("yyyy-MM-dd"), i.Until)));
        var stored = Assert.Single((await job.Db.Collection("marketFundamentals/_compare/days").GetSnapshotAsync(ct)).Documents);
        Assert.DoesNotContain("owner", stored.GetValue<string>("json"));

        // The same window again: nothing is asked or counted twice.
        await run.Tables.Collect(job.Jobs, ct);
        await run.Positions.Sweep(ct);
        Assert.Equal(asked, job.Sources.Asked.Count);
        Assert.Equal(55, (await report.ReadAsync(ct)).Value!.Indicators.Single(i => i.Indicator == "pl").Compared);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task EachPageIsTurnedOffAloneAndTheRestGoesOn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        string[] pages = ["fundamentus", "investidor10"];
        foreach (var off in pages)
        {
            using var job = new Job();
            await job.Hold("TEST12", "Ações BR", ct);
            await job.Hold("FUND12", "FIIs", ct);
            job.Live.Set("market.disabledAdapters", new object[] { off });
            var run = job.Start();
            Assert.True(await run.Tables.Collect(job.Jobs, ct));
            Assert.Equal((2, 0), await run.Positions.Sweep(ct));
            Assert.All(pages, p => Assert.Equal(p == off ? 0 : 2, job.Sources.Count(p)));
            var share = (await run.Market.Find("TEST12", null, ct))!;
            Assert.Equal((10, 14), (share.Data.Pl, share.Data.RoicPct));
            var lease = await job.Jobs.ReserveAsync("read", "v1", TimeSpan.FromSeconds(30), ct);
            var read = (await run.Market.Collect("TEST12", "Ações BR", lease.Step("pages"), ct))!;
            Assert.Equal(pages.Where(p => p != off), read.Sources.Select(s => s.Source));
            Assert.Equal([off + "_disabled"], read.Unavailable);

            // On again in the same window: nothing waits for what was off.
            job.Live.Set("market.disabledAdapters", Array.Empty<object>());
            Assert.True(await run.Tables.Collect(job.Jobs, ct));
            lease = await job.Jobs.ReserveAsync("read-on", "v1", TimeSpan.FromSeconds(30), ct);
            read = (await run.Market.Collect("TEST12", "Ações BR", lease.Step("pages"), ct))!;
            Assert.Equal(pages, read.Sources.Select(s => s.Source));
            Assert.Empty(read.Unavailable);

            // Off again: what is stored is not read either, and nothing is asked.
            var asked = job.Sources.Asked.Count;
            job.Live.Set("market.disabledAdapters", new object[] { "fundamentus", "investidor10" });
            await job.NextCycle(ct);
            await job.Db.Document("marketFundamentals/stock-TEST12").DeleteAsync(cancellationToken: ct);
            run = job.Start();
            Assert.True(await run.Tables.Collect(job.Jobs, ct));
            Assert.Equal((2, 0), await run.Positions.Sweep(ct));
            Assert.DoesNotContain(job.Sources.Asked.Skip(asked), u => pages.Any(u.Contains));
        }
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task WhatAPageThatNoLongerExistsLeftIsNeitherReadNorShown()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var job = new Job();
        await job.Hold("TEST12", "Ações BR", ct);
        var now = DateTimeOffset.UtcNow;
        var (today, before) = (now.ToString("yyyy-MM-dd"), now.AddDays(-3).ToString("yyyy-MM-dd"));
        MarketReading Row(string source, double pvp) => new(source, now, new(null, pvp, null, null, null, null, null, null), "Synthetic", "11.222.333/0001-81", Cash: []);
        var page = job.Db.Document("marketFundamentals/stock-TEST12");
        await page.SetAsync(new Dictionary<string, object>
        {
            ["json"] = System.Text.Json.JsonSerializer.Serialize(new
            { Readings = new[] { Row("retired", 77), Row("investidor10", 3) }, Unavailable = new[] { "retired" }, RetryAt = now.AddHours(6) })
        }, cancellationToken: ct);
        foreach (var day in new[] { today, before })
            await job.Db.Document("marketFundamentals/_compare/days/" + day).SetAsync(new Dictionary<string, object>
            { ["json"] = """{"pvp":{"retired":{"TEST12":90},"investidor10":{"TEST12":50}},"lpa":{"retired":{"TEST12":90}}}""" }, cancellationToken: ct);

        var report = new FundamentalsComparisonReader(job.Factory);
        var pvp = Assert.Single((await report.ReadAsync(ct)).Value!.Indicators);
        Assert.Equal(("pvp", 2, 50), (pvp.Indicator, pvp.Compared, pvp.MedianDiffPct));

        var run = job.Start();
        var lease = await job.Jobs.ReserveAsync("read", "v1", TimeSpan.FromSeconds(30), ct);
        var read = (await run.Market.Collect("TEST12", "Ações BR", lease.Step("pages"), ct))!;
        Assert.Equal(["investidor10"], read.Sources.Select(s => s.Source));
        Assert.Equal(3, read.Data.Pvp);
        Assert.Empty(read.Unavailable);
        Assert.Equal(0, job.Sources.Count("investidor10"));

        // The next writing of each document leaves it out.
        await page.UpdateAsync("json", (await page.GetSnapshotAsync(ct)).GetValue<string>("json").Replace(now.AddHours(6).ToString("yyyy-MM-dd'T'HH"), "2026-01-01T00"), cancellationToken: ct);
        lease = await job.Jobs.ReserveAsync("again", "v1", TimeSpan.FromSeconds(30), ct);
        await run.Market.Collect("TEST12", "Ações BR", lease.Step("pages"), ct);
        Assert.DoesNotContain("retired", (await page.GetSnapshotAsync(ct)).GetValue<string>("json"));
        Assert.True(await run.Market.Compare(job.Jobs, [new("pvp", "investidor10", "TEST13", DateOnly.FromDateTime(now.UtcDateTime), 1)], [], ct));
        var stored = (await job.Db.Document("marketFundamentals/_compare/days/" + today).GetSnapshotAsync(ct)).GetValue<string>("json");
        Assert.DoesNotContain("retired", stored);
        Assert.Contains("TEST13", stored);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task TheIssuerIsKnownWithoutThePagesAndAskedOnceAWeek()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var job = new Job();
        await job.Hold("TEST12", "Ações BR", ct);
        await job.Hold("FUND12", "FIIs", ct);
        var report = new FundamentalsComparisonReader(job.Factory);
        async Task<IssuerOrigins> Identity() => (await report.ReadAsync(ct)).Value!.Identity!;

        job.Sources.WithoutPages = true;
        var run = job.Start();
        await run.Tables.Collect(job.Jobs, ct);
        Assert.Null((await report.ReadAsync(ct)).Value!.Identity);
        Assert.Equal((2, 0), await run.Positions.Sweep(ct));
        // Only the share is counted.
        var identity = await Identity();
        Assert.Equal((0, 0, 1, 0, 0), (identity.Pinned, identity.Official, identity.Brapi, identity.Page, identity.Missing));
        Assert.Empty(identity.Divergent);
        var reader = job.Start().Market;
        Assert.Equal(("11.222.333/0001-81", "single"), ((await reader.Find("TEST12", null, ct))!.Cnpj, (await reader.Find("TEST12", null, ct))!.IdentityStatus));

        // The list of the portfolio, from what is stored.
        var asked = job.Sources.Asked.Count;
        var book = await new FirestorePortfolioRepository(job.Db).ReadCompleteAsync("owner", ct);
        var rows = (await job.Start().Official.Portfolio(book, ct)).ToDictionary(r => r.Ticker);
        Assert.Equal(("brapi", 10d, "single"), (rows["TEST12"].Source, rows["TEST12"].Metrics["pl"].Value, rows["TEST12"].Checks!["pl"].Status));
        Assert.Equal((8d, 2.5), (rows["FUND12"].Metrics["dividendYieldPct"].Value, rows["FUND12"].Metrics["vacancyPct"].Value));
        Assert.Equal(["dividend_yield_unavailable", "ev_ebitda_unavailable"], rows["TEST12"].Issues);
        Assert.Equal(asked, job.Sources.Asked.Count);

        // Another window, with a page that says another company: the return is asked again and the number is not.
        await job.NextWindow(TimeSpan.FromHours(6), ct);
        job.Sources.WithoutPages = false;
        job.Sources.PageCnpj = " CNPJ 33.000.167/0001-01 ";
        await job.Start().Positions.Sweep(ct);
        Assert.Equal((2, 1), (job.Sources.Count("financial-data"), job.Sources.Count("stocks/profile")));
        identity = await Identity();
        Assert.Equal((1, 0), (identity.Brapi, identity.Page));
        Assert.Equal(["TEST12"], identity.Divergent);

        // A week later it is asked again, and a refusal leaves what was known.
        await job.NextWindow(TimeSpan.FromDays(7), ct);
        job.Sources.Refused = "stocks/profile";
        await job.Start().Positions.Sweep(ct);
        Assert.Equal(2, job.Sources.Count("stocks/profile"));
        Assert.Equal("11.222.333/0001-81", (await job.Start().Market.Find("TEST12", null, ct))!.Cnpj);
        Assert.Equal(1, (await Identity()).Brapi);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task AFundHasItsTwoVacanciesAndAYieldWithAndWithoutTheCollection()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var job = new Job();
        await job.Hold("FUND12", "FIIs", ct);
        // As it was stored before: the vacancy of the manager under the name of the other.
        foreach (var ticker in new[] { "FUND12", "GONE11" })
        {
            var own = new OfficialIndicators(ticker, "FIIs", "CVM+B3", DateTimeOffset.UtcNow) { IssuerId = "11.222.333/0001-81", Issues = ["manager_vacancy_required", "no_b3_events"] };
            own.Add("pvp", 1.5, "x", "own");
            own.Add("vacancyPct", 1.1, "%", "Manager report", "reviewed");
            await job.Db.Document("officialIndicators/fund-" + ticker).SetAsync(
                new Dictionary<string, object> { ["json"] = System.Text.Json.JsonSerializer.Serialize(own) }, cancellationToken: ct);
        }
        Task<ConsolidatedMarket?> Read(string ticker, string? category = null) => ((IConsolidatedMarketReader)job.Start().Market).ReadAsync(ticker, category, ct);

        // Nothing collected yet: the physical one is absent, and the other is not in its place.
        var before = (await Read("FUND12"))!;
        Assert.Equal((null, 9.9, 1.1), (before.Data.VacancyPct, before.Data.DividendYieldPct, before.FinancialVacancy!.ValuePct));
        Assert.Equal(["brapi", "brapi_not_collected"], before.Unavailable);
        Assert.Equal("2026-12-30", before.DividendYieldOrigin!.ReferenceDate);
        Assert.DoesNotContain("vacancyPct", before.Official!.Metrics.Keys);
        Assert.Equal(["no_b3_events"], before.Official.Issues);
        job.Readings.Broken = true;
        Assert.Null((await Read("FUND12"))!.Data.DividendYieldPct);
        job.Readings.Broken = false;

        var run = job.Start();
        Assert.True(await run.Tables.Collect(job.Jobs, ct));
        Assert.Equal((1, 0), await run.Positions.Sweep(ct));
        job.Readings.Asked.Clear();
        var after = (await Read("FUND12"))!;
        Assert.Equal((2.5, 8, 1.1), (after.Data.VacancyPct, after.Data.DividendYieldPct, after.FinancialVacancy!.ValuePct));
        Assert.Empty(after.Unavailable);
        Assert.Null(after.DividendYieldOrigin);
        // The provider has the yield, and a share has no reading of a fund.
        await Read("TEST12");
        Assert.Empty(job.Readings.Asked);

        // A fund that is not in the collection, and one that nobody knows but the profile says is a fund.
        var gone = (await Read("GONE11"))!;
        Assert.Equal((1.5, 9.9), (gone.Data.Pvp, gone.Data.DividendYieldPct));
        Assert.Equal(["brapi", "brapi_not_listed"], gone.Unavailable);
        Assert.Null(gone.FinancialVacancy);
        // Neither the collection nor the own calculation has it: its own reading answers, and says why.
        var only = (await Read("NONE11"))!;
        Assert.Equal((9.9, "FIIs"), (only.Data.DividendYieldPct, only.AssetClass));
        Assert.Equal(["brapi", "brapi_not_listed"], only.Unavailable);
        Assert.Equal(9.9, (await Read("NONE11", "FIIs"))!.Data.DividendYieldPct);
        job.Readings.Broken = true;
        Assert.Null(await Read("NONE11"));
        job.Readings.Broken = false;
        // The jobs and the portfolio do not ask for it.
        Assert.Null(await job.Start().Market.Find("NONE11", null, ct));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task ARefusalOfTheProviderIsToldAndStopsNothingElse()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        using var job = new Job();
        await job.Hold("TEST12", "Ações BR", ct);
        var run = job.Start();

        // Half a market is not the market: the second page fails, so the first is not kept.
        job.Sources.Refused = "stocks/screener?sortBy=symbol&sortOrder=asc&page=2";
        Assert.False(await run.Tables.Collect(job.Jobs, ct));
        Assert.False((await job.Db.Document("marketFundamentals/brapi-stocks").GetSnapshotAsync(ct)).Exists);
        foreach (var page in new[] { "brapi-fiis", "resultado", "fii_resultado" })
            Assert.True((await job.Db.Document("marketFundamentals/" + page).GetSnapshotAsync(ct)).Exists, page);
        // The position has only what was scraped, and that is not served.
        Assert.Equal((1, 1), await run.Positions.Sweep(ct));
        Assert.True(await run.Market.Find("TEST12", null, ct) is null or { Data.Pl: null });

        // Not in the screener, so not asked: it would take the whole batch down.
        Assert.Equal(0, job.Sources.Count("financial-data"));

        // The next cycle recovers, and the refusal of the complement costs only the complement.
        await job.NextCycle(ct);
        job.Sources.Refused = "financial-data";
        run = job.Start();
        Assert.True(await run.Tables.Collect(job.Jobs, ct));
        Assert.Equal((1, 1), await run.Positions.Sweep(ct));
        Assert.True((await run.Market.Find("TEST12", null, ct))!.Data is { Pl: 10, RoicPct: null });

        await job.NextCycle(ct);
        job.Sources.Refused = null;
        Assert.Equal((1, 0), await run.Positions.Sweep(ct));
        Assert.Equal(14, (await run.Market.Find("TEST12", null, ct))!.Data.RoicPct);

        // What was collected stays when the provider refuses later.
        await job.NextCycle(ct);
        job.Sources.Refused = "screener";
        Assert.False(await run.Tables.Collect(job.Jobs, ct));
        Assert.Equal(10, (await job.Start().Market.Find("TEST12", null, ct))!.Data.Pl);
    }
}
