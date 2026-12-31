using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Tests.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Xunit.Abstractions;

namespace CompreiNoTopo.Tests.Integration;

// Reads the live provider once and answers the open points of the plan. Never runs without being asked to.
// Only answers about the provider's own test tickers are recorded. The key, the account and any other
// ticker appear in neither the recorded files nor the output.
[Trait("Category", "Integration")]
public sealed class BrapiLiveProbeTests(ITestOutputHelper output)
{
    private const string Api = "https://brapi.dev/api/";
    private static readonly string? Key = MarketProxyService.GetBrapiToken();

    /// Recorded name and address. Every ticker here is one the provider publishes for tests.
    private static readonly (string File, string Path)[] Open =
    [
        ("stocks-quote.PETR4", "v2/stocks/quote?symbols=PETR4"),
        ("stocks-quote.lote", "v2/stocks/quote?symbols=PETR4,VALE3,ITUB4,MGLU3"),
        ("stocks-historical.PETR4", "v2/stocks/historical?symbols=PETR4&range=5d&interval=1d&includeRaw=true"),
        ("stocks-dividends.ITUB4", "v2/stocks/dividends?symbols=ITUB4&includeRaw=true"),
        ("quote-dividends.ITUB4", "quote/ITUB4?fundamental=true&dividends=true"),
        ("funds-dividends.MXRF11", "v2/funds/dividends?symbols=MXRF11"),
        ("fii-dividends.MXRF11", "v2/fii/dividends?symbols=MXRF11&startDate=2016-01-01"),
        ("fii-dividends.HGLG11", "v2/fii/dividends?symbols=HGLG11&startDate=2016-01-01"),
        ("fii-indicators.MXRF11", "v2/fii/indicators?symbols=MXRF11"),
        ("stocks-profile.PETR4", "v2/stocks/profile?symbols=PETR4"),
        ("stocks-statistics.PETR4", "v2/stocks/statistics?symbols=PETR4"),
        ("stocks-financial-data.PETR4", "v2/stocks/financial-data?symbols=PETR4"),
        ("stocks-income-statement.PETR4", "v2/stocks/income-statement?symbols=PETR4"),
        ("stocks-balance-sheet.PETR4", "v2/stocks/balance-sheet?symbols=PETR4"),
        ("stocks-cash-flow.PETR4", "v2/stocks/cash-flow?symbols=PETR4"),
        ("stocks-income-statement.ITUB4", "v2/stocks/income-statement?symbols=ITUB4"),
        ("stocks-balance-sheet.ITUB4", "v2/stocks/balance-sheet?symbols=ITUB4"),
        ("stocks-income-statement.PETR4.quarterly", "v2/stocks/income-statement?symbols=PETR4&period=quarterly&startDate=2024-01-01"),
        ("stocks-balance-sheet.PETR4.quarterly", "v2/stocks/balance-sheet?symbols=PETR4&period=quarterly&startDate=2024-01-01"),
        ("stocks-cash-flow.PETR4.quarterly", "v2/stocks/cash-flow?symbols=PETR4&period=quarterly&startDate=2024-01-01"),
        ("stocks-financial-data.PETR4.history", "v2/stocks/financial-data?symbols=PETR4&mode=history&period=annual"),
        ("fii-indicators-history.MXRF11", "v2/fii/indicators/history?symbols=MXRF11&startDate=2026-01-01"),
        ("fii-properties.MXRF11", "v2/fii/properties?symbols=MXRF11"),
        ("fii-properties-history.HGLG11", "v2/fii/properties/history?symbols=HGLG11&startDate=2024-01-01"),
        ("treasury-indicators.selic-2031", "v2/treasury/indicators?symbols=tesouro-selic-01032031"),
        ("treasury-history.selic-2031", "v2/treasury/indicators/history?symbols=tesouro-selic-01032031&startDate=2000-01-01"),
        ("options-expirations.PETR4", "v2/options/expirations?underlying=PETR4"),
        ("options-chain.PETR4", "v2/options/chain?underlying=PETR4&expirationDate=2027-01-15&date=2026-12-29&minStrike=16&maxStrike=30"),
        ("options-analytics.PETR4", "v2/options/analytics?underlying=PETR4&expirationDate=2027-01-15&date=2026-12-29&minStrike=16&maxStrike=30&limit=500"),
        ("options-iv-rank.PETR4", "v2/options/iv-rank?underlying=PETR4"),
        ("futures-term-structure.WIN", "v2/futures/term-structure?asset=WIN"),
        ("stocks-earnings-calendar.PETR4", "v2/stocks/earnings-calendar?symbols=PETR4&from=2026-01-01&to=2027-06-30&page=1&limit=100"),
        ("stocks-insider-transactions.PETR4", "v2/stocks/insider-transactions?symbols=PETR4&startDate=2026-06-01&endDate=2026-11-30&page=1&limit=100"),
        ("stocks-shareholders.PETR4", "v2/stocks/shareholders?symbols=PETR4"),
        ("futures-options-expirations.BGI", "v2/futures/options/expirations?underlying=BGI"),
        ("tickers.PETR4", "v2/tickers?isin=BRPETRACNPR6"),
        ("tickers-coverage.teste", "v2/tickers/coverage?symbols=PETR4,PETR4F,MXRF11"),
        ("tickers-renames.PETR4", "v2/tickers/renames?symbols=PETR4"),
        ("market-calendar.2026", "v2/market/calendar?year=2026"),
        ("market-status.b3", "v2/market/status"),
        ("macro-available.todos", "v2/macro/available")
    ];

    /// The same tickers in routes that ask for a key.
    private static readonly (string File, string Path)[] Keyed =
    [
        ("stocks-quote.MXRF11", "v2/stocks/quote?symbols=MXRF11"),
        ("stocks-quote.PETR4F", "v2/stocks/quote?symbols=PETR4F"),
        ("stocks-historical.MXRF11", "v2/stocks/historical?symbols=MXRF11&range=5d&interval=1d&includeRaw=true"),
        ("stocks-historical.PETR4F", "v2/stocks/historical?symbols=PETR4F&range=5d&interval=1d&includeRaw=true"),
        ("stocks-historical.IFIX", "v2/stocks/historical?symbols=IFIX&range=5d&interval=1d"),
        ("macro.selic-cdi", "v2/macro?symbols=selic,cdi&limit=3"),
        ("fii-properties.HGLG11", "v2/fii/properties?symbols=HGLG11"),
        ("fii-portfolio.HGLG11", "v2/fii/portfolio?symbols=HGLG11"),
        ("stocks-screener.PETR4", "v2/stocks/screener?search=PETR4&limit=1"),
        ("funds-screener.HGLG11", "v2/funds/screener?assetType=fii&search=HGLG11&limit=1"),
        ("stocks-screener.PETR4.limites", "v2/stocks/screener?search=PETR4&sortBy=symbol&sortOrder=asc&page=1&limit=200&marketCapMin=1000000000&trailingPEMax=1000"),
        ("stocks-screener.PETR4.vazio", "v2/stocks/screener?search=PETR4&sortBy=symbol&sortOrder=asc&page=1&limit=200&returnOnEquityMin=1000"),
        ("funds-screener.HGLG11.limites", "v2/funds/screener?assetType=fii&search=HGLG11&sortBy=symbol&sortOrder=asc&page=1&limit=200&equityMin=1000000000&dividendYieldMin=0.01"),
        ("funds-holdings.HGLG11", "v2/funds/holdings?symbols=HGLG11&view=lookthrough&limit=5"),
        ("funds-holdings.BOVA11", "v2/funds/holdings?symbols=BOVA11&view=lookthrough&limit=500&page=1"),
        ("funds-holdings.WRLD11", "v2/funds/holdings?symbols=WRLD11&view=lookthrough&limit=500&page=1"),
        ("funds-holdings.WRLD11.last", "v2/funds/holdings?symbols=WRLD11&view=lookthrough&limit=500&page=20"),
        ("funds-holdings.XFIX11", "v2/funds/holdings?symbols=XFIX11&view=lookthrough&limit=500&page=1"),
        ("funds-holdings.BIVB39", "v2/funds/holdings?symbols=BIVB39&view=lookthrough&limit=500&page=1"),
        ("funds-holdings.KDIF11", "v2/funds/holdings?symbols=KDIF11&view=lookthrough&limit=500&page=1"),
        ("funds-holdings.desconhecido", "v2/funds/holdings?symbols=ZZZZ11&view=lookthrough&limit=500&page=1"),
        ("futures-term-structure.DI1", "v2/futures/term-structure?asset=DI1"),
        ("futures-term-structure.DAP", "v2/futures/term-structure?asset=DAP"),
        ("options-expirations.sem-opcoes", "v2/options/expirations?underlying=MXRF11"),
        ("options-iv-rank.sem-opcoes", "v2/options/iv-rank?underlying=MXRF11"),
        ("options-chain.sem-opcoes", "v2/options/chain?underlying=MXRF11&expirationDate=2027-01-15")
    ];

    /// What the calendar and the reading of the owners ask, as they ask it. Recorded by a test of its own.
    private static readonly (string File, string Path)[] Companies =
    [
        ("stocks-earnings-calendar.lote", "v2/stocks/earnings-calendar?symbols=PETR4,VALE3,ITUB4,MGLU3&from=2026-01-01&to=2027-12-31&page=1&limit=100"),
        ("stocks-insider-transactions.PETR4.24-meses", "v2/stocks/insider-transactions?symbols=PETR4&startDate=2025-01-01&endDate=2026-12-31&page=1&limit=100"),
        ("stocks-insider-transactions.PETR4.24-meses.2", "v2/stocks/insider-transactions?symbols=PETR4&startDate=2025-01-01&endDate=2026-12-31&page=2&limit=100"),
        ("stocks-shareholders.MGLU3", "v2/stocks/shareholders?symbols=MGLU3"),
        // MGLU3 had a private issue in the first months of 2024. The second start is after it.
        ("stocks-dividends.MGLU3.subscricoes", "v2/stocks/dividends?symbols=MGLU3&startDate=2023-01-01&includeRaw=true"),
        ("stocks-dividends.MGLU3.depois", "v2/stocks/dividends?symbols=MGLU3&startDate=2025-01-01&includeRaw=true")
    ];

    private readonly record struct Answer(int Status, string Body, int? Remaining, int? Limit, string? Reset);

    /// The routes the provider answers without a key: BRAPI_PROBE=1.
    [IntegrationFact("BRAPI_PROBE")]
    public async Task OpenRoutesAnswerForTheTestTickers()
    {
        using var http = Client(null);
        await RecordAsync(http, Open);
    }

    /// The routes and the account counts that need the key: BRAPI_TOKEN in the process environment.
    [IntegrationFact("BRAPI_TOKEN", null)]
    public async Task KeyedRoutesAnswerAndABatchIsMeasuredAgainstTheQuota()
    {
        Assert.False(string.IsNullOrEmpty(Key), "BRAPI_TOKEN tem caractere inválido.");
        using var http = Client(Key);

        // S1 and S8. Three readings in a row: one ticker, twenty, one again. The production service may spend a few in between.
        var names = Rows(await GetAsync(http, "v2/tickers?type=stock&limit=20"), "results").Select(t => t.GetProperty("symbol").GetString()!).ToArray();
        Assert.Equal(20, names.Length);
        var before = await UsageAsync(http);
        var one = await GetAsync(http, "v2/stocks/quote?symbols=PETR4");
        var batch = await GetAsync(http, "v2/stocks/quote?symbols=" + string.Join(',', names));
        var last = await GetAsync(http, "v2/stocks/quote?symbols=PETR4");
        await Task.Delay(TimeSpan.FromSeconds(10)); // the account count may lag a few seconds
        var after = await UsageAsync(http);
        Assert.Equal(200, batch.Status);
        output.WriteLine($"S1 respostas no lote: {Rows(batch, "results").Count()} de 20");
        output.WriteLine($"S1 RateLimit-Remaining: lote gastou {one.Remaining - batch.Remaining}, um ticker gastou {batch.Remaining - last.Remaining}");
        output.WriteLine($"S1 currentUsage: três requisições somaram {after.Current - before.Current}");
        output.WriteLine($"S8 RateLimit-Limit = {one.Limit}, planLimit = {before.Limit}, RateLimit-Reset = {one.Reset}, janela = {before.Window}");
        output.WriteLine($"S8 remainingUsage - RateLimit-Remaining = {after.Remaining - last.Remaining}");

        // S3 by type, with the most traded of each. Neither the ticker nor the answer is kept.
        foreach (var type in new[] { "stock", "unit", "fii", "etf", "bdr", "fi-infra", "fi-agro" })
        {
            var found = Rows(await GetAsync(http, $"v2/tickers?subType={type}&limit=1"), "results").FirstOrDefault();
            if (found.ValueKind != JsonValueKind.Object) { output.WriteLine($"S3 {type}: sem ativo na lista"); continue; }
            var symbol = found.GetProperty("symbol").GetString();
            var quote = await GetAsync(http, $"v2/stocks/quote?symbols={symbol}");
            var bars = await GetAsync(http, $"v2/stocks/historical?symbols={symbol}&range=5d&interval=1d&includeRaw=true");
            output.WriteLine($"S3 {type}: cotação {quote.Status}, histórico {bars.Status}");
        }
        await RecordAsync(http, Keyed);
    }

    /// The whole of both screeners, as the reader asks for it. Only counts are written: no ticker and no answer is kept.
    [IntegrationFact("BRAPI_TOKEN", null)]
    public async Task TheScreenersAnswerEveryPageWithTheFieldsTheReaderNeeds()
    {
        Assert.False(string.IsNullOrEmpty(Key), "BRAPI_TOKEN tem caractere inválido.");
        using var http = Client(Key);
        foreach (var route in new[] { "v2/stocks/screener?", "v2/funds/screener?assetType=fii&",
            "v2/funds/screener?assetType=fiinfra&", "v2/funds/screener?assetType=fiagro&", "v2/funds/screener?assetType=fip&", "v2/funds/screener?assetType=fidc&" })
        {
            var rows = new List<JsonElement>();
            for (var page = 1; page <= 10; page++)
            {
                var answer = await GetAsync(http, $"{route}sortBy=symbol&sortOrder=asc&page={page}&limit=200");
                Assert.Equal(200, answer.Status);
                rows.AddRange(Rows(answer, "results"));
                using var document = JsonDocument.Parse(answer.Body);
                var pagination = document.RootElement.GetProperty("pagination");
                output.WriteLine($"{route} página {page}: {rows.Count} de {pagination.GetProperty("totalItems").GetInt32()}");
                if (!pagination.GetProperty("hasNextPage").GetBoolean()) break;
            }
            string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
            output.WriteLine($"{route} códigos distintos: {rows.Select(r => Text(r, "symbol")).Distinct().Count()}, fracionários: {rows.Count(r => Text(r, "symbol")?.EndsWith('F') == true)}");
            foreach (var type in rows.GroupBy(r => Text(r, "subType"))) output.WriteLine($"{route} subType {type.Key ?? "nulo"}: {type.Count()}");
            foreach (var block in new[] { "quote", "metrics" })
                foreach (var field in rows.Where(r => r.TryGetProperty(block, out var b) && b.ValueKind == JsonValueKind.Object)
                    .SelectMany(r => r.GetProperty(block).EnumerateObject()).GroupBy(f => f.Name))
                    output.WriteLine($"{route} {block}.{field.Key}: {field.Count(f => f.Value.ValueKind == JsonValueKind.Number)} com valor de {rows.Count}");
        }
    }

    /// The news of the public test ticker and of the market, also through the reader. The answers are recorded without the text,
    /// which belongs to the publishers, and without any other ticker. The output has only counts.
    [IntegrationFact("BRAPI_TOKEN", null)]
    public async Task TheNewsAnswerWithTheFieldsTheReaderNeeds()
    {
        Assert.False(string.IsNullOrEmpty(Key), "BRAPI_TOKEN tem caractere inválido.");
        using var http = Client(Key);
        foreach (var (file, ticker, route) in new (string, string?, string)[] { ("news.PETR4", "PETR4", "v2/news?tickers=PETR4&limit=50&includeArticle=false"),
            ("news-market", null, "v2/news/market?limit=50&includeArticle=false") })
        {
            var answer = await GetAsync(http, route);
            Assert.Equal(200, answer.Status);
            var rows = Rows(answer, "results").ToArray();
            output.WriteLine($"{route}: {rows.Length} notícias");
            foreach (var field in rows.SelectMany(r => r.EnumerateObject()).GroupBy(f => f.Name))
                output.WriteLine($"{route} {field.Key}: {field.Count(f => f.Value.ValueKind != JsonValueKind.Null)} com valor, {string.Join('/', field.Select(f => f.Value.ValueKind).Distinct())}");
            foreach (var type in rows.GroupBy(r => r.GetProperty("eventType").GetString())) output.WriteLine($"{route} eventType {type.Key}: {type.Count()}");

            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var replay = new Replay(answer.Body);
            var client = new BrapiClient(new StubHttpClientFactory(replay), new(cache), () => "replay");
            var read = await new BrapiNewsReader(client, new(client), cache).ReadAsync(ticker is null ? [] : [ticker], null, null, default);
            output.WriteLine($"{route} no leitor: completa {read.Complete}, {read.Items.Count} itens, {read.Items.Count(n => n.Link is null)} sem endereço, " +
                $"{read.Items.Count(n => n.PublishedAt is null)} sem data, {read.Items.Count(n => n.EventType is null)} sem tipo, " +
                $"{read.Items.Count(n => n.Importance is null)} sem importância, {read.Items.Count(n => ticker is not null && !n.RelatedTickers.Contains(ticker))} sem o ticker pedido");

            Directory.CreateDirectory(Folder());
            var shape = NewsRecording.WithoutText(answer.Body);
            Assert.DoesNotContain(Key!, shape, StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(Folder(), file + ".json"), shape + "\n", new UTF8Encoding(false));
            Assert.True(read.Complete, "O leitor não entendeu a resposta.");
            Assert.Equal(rows.Length, read.Items.Count);
        }
    }

    /// The options and the curve alone, in about twenty requests. The answers of DI1, DAP and of the asset without options are recorded; of the whole
    /// chain of the public test ticker, too large to keep, only counts are written.
    [IntegrationFact("BRAPI_TOKEN", null)]
    public async Task TheOptionsAndTheCurveAnswerWithWhatTheReaderNeeds()
    {
        Assert.False(string.IsNullOrEmpty(Key), "BRAPI_TOKEN tem caractere inválido.");
        using var http = Client(Key);
        await RecordAsync(http, [.. Keyed.Where(k => k.File.StartsWith("options-", StringComparison.Ordinal) || k.File.StartsWith("futures-", StringComparison.Ordinal))]);

        static double? Number(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
        static string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static string? Date(Answer answer)
        {
            using var document = JsonDocument.Parse(answer.Body);
            return Text(document.RootElement, "date");
        }

        foreach (var asset in new[] { "DI1", "DAP" })
        {
            var rows = Rows(await GetAsync(http, $"v2/futures/term-structure?asset={asset}"), "contracts").ToArray();
            output.WriteLine($"{asset}: {rows.Length} contratos, {rows.Count(r => Number(r, "settlementRate") is not null)} com taxa, de {rows.Min(r => Number(r, "settlementRate"))} a {rows.Max(r => Number(r, "settlementRate"))}");
            foreach (var day in rows.GroupBy(r => Number(r, "date")))
                output.WriteLine($"{asset} pregão {(day.Key is { } at ? DateTimeOffset.FromUnixTimeSeconds((long)at).ToString("O") : "ausente")}: {day.Count()}");
        }

        using var listed = JsonDocument.Parse((await GetAsync(http, "v2/options/expirations?underlying=PETR4")).Body);
        var expirations = listed.RootElement.GetProperty("expirations").EnumerateArray().Select(e => e.GetString()!).ToArray();
        output.WriteLine($"PETR4: {expirations.Length} vencimentos");
        foreach (var expiration in expirations.Skip(1).Take(4))
        {
            var analytics = await GetAsync(http, $"v2/options/analytics?underlying=PETR4&expirationDate={expiration}&limit=500");
            var chain = await GetAsync(http, $"v2/options/chain?underlying=PETR4&expirationDate={expiration}");
            var same = await GetAsync(http, $"v2/options/chain?underlying=PETR4&expirationDate={expiration}&date={Date(analytics)}");
            var known = Rows(analytics, "analytics").Select(a => Text(a, "symbol")).ToHashSet();
            var series = Rows(same, "series").ToArray();
            bool Traded(JsonElement s) => Number(s, "date") is { } at && DateTimeOffset.FromUnixTimeSeconds((long)at).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == Date(analytics);
            output.WriteLine($"{expiration}: análise {analytics.Status} de {Date(analytics)} com {known.Count}, grade {chain.Status} de {Date(chain)}, no mesmo pregão {same.Status} com {series.Length} séries e {same.Body.Length} caracteres");
            output.WriteLine($"{expiration}: negociadas no pregão {series.Count(Traded)}, na análise sem negócio no pregão {series.Count(s => !Traded(s) && known.Contains(Text(s, "symbol")))}, com negócio e fora da análise {series.Count(s => Traded(s) && !known.Contains(Text(s, "symbol")))}");
        }
    }

    /// Results, administrators, owners and subscriptions. The test tickers are recorded; of twenty units and of the whole
    /// calendar only counts are written: no ticker and no answer is kept.
    [IntegrationFact("BRAPI_TOKEN", null)]
    public async Task TheCompanyRoutesAnswerWithTheFieldsTheReaderNeeds()
    {
        Assert.False(string.IsNullOrEmpty(Key), "BRAPI_TOKEN tem caractere inválido.");
        using var http = Client(Key);
        await RecordAsync(http, Companies);

        static string Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.ToString() : "ausente";
        void Count(string title, IEnumerable<string> values)
        {
            foreach (var value in values.GroupBy(v => v)) output.WriteLine($"{title} {value.Key}: {value.Count()}");
        }

        var today = DateTime.UtcNow;
        var calendar = await GetAsync(http, $"v2/stocks/earnings-calendar?from={today.AddMonths(-3):yyyy-MM-dd}&to={today.AddMonths(6):yyyy-MM-dd}&dateStatus=estimated&page=1&limit=100");
        var moved = await GetAsync(http, $"v2/stocks/earnings-calendar?from={today.AddMonths(-3):yyyy-MM-dd}&to={today.AddMonths(6):yyyy-MM-dd}&dateStatus=confirmed&page=1&limit=100");
        output.WriteLine($"resultados: estimados {calendar.Status}, confirmados {moved.Status}");
        var results = Rows(calendar, "results").Concat(Rows(moved, "results")).ToArray();
        Count("resultados dateStatus/status", results.Select(r => $"{Text(r, "dateStatus")}/{Text(r, "status")}"));
        var changes = results.Where(r => r.TryGetProperty("dateChanges", out var c) && c.ValueKind == JsonValueKind.Array)
            .SelectMany(r => r.GetProperty("dateChanges").EnumerateArray().Select(c => (Row: r, Change: c))).ToArray();
        Count("remarcação field", changes.Select(c => Text(c.Change, "field")));
        output.WriteLine($"remarcação que chega à data atual: {changes.Count(c => Text(c.Change, "to").StartsWith(Text(c.Row, "date"), StringComparison.Ordinal))} de {changes.Length}");
        output.WriteLine($"resultados de um FII: {(await GetAsync(http, "v2/stocks/earnings-calendar?symbols=MXRF11&from=2026-01-01&to=2026-12-31")).Status}");

        var units = string.Join(',', Rows(await GetAsync(http, "v2/tickers?subType=unit&limit=20"), "results").Select(t => t.GetProperty("symbol").GetString()));
        var trades = await GetAsync(http, $"v2/stocks/insider-transactions?symbols={units}&startDate={today.AddMonths(-23):yyyy-MM}-01&endDate={today:yyyy-MM-dd}&page=1&limit=100");
        output.WriteLine($"administradores: {trades.Status}");
        var data = Rows(trades, "results").Select(r => r.GetProperty("data")).Where(d => d.ValueKind == JsonValueKind.Object).ToArray();
        Count("administradores, páginas por companhia:", data.Select(d => $"{Math.Ceiling(d.GetProperty("pagination").GetProperty("total").GetInt32() / 100.0)}"));
        var rows = data.SelectMany(d => d.GetProperty("transactions").EnumerateArray()).ToArray();
        foreach (var field in new[] { "movementType", "securityType", "companyRelation", "roleGroup" }) Count("administradores " + field, rows.Select(r => Text(r, field)));
    }

    private sealed class Replay(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static HttpClient Client(string? key)
    {
        var http = new HttpClient { BaseAddress = new Uri(Api), Timeout = TimeSpan.FromSeconds(30) };
        if (key is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    private static async Task<Answer> GetAsync(HttpClient http, string path)
    {
        using var response = await http.GetAsync(path);
        int? Number(string name) => response.Headers.TryGetValues(name, out var values) &&
            int.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        return new((int)response.StatusCode, await response.Content.ReadAsStringAsync(), Number("RateLimit-Remaining"),
            Number("RateLimit-Limit"), response.Headers.TryGetValues("RateLimit-Reset", out var reset) ? reset.First() : null);
    }

    /// Only the numbers of the count. The rest of the account is not read.
    private static async Task<(long Current, long Remaining, long Limit, string? Window)> UsageAsync(HttpClient http)
    {
        var answer = await GetAsync(http, "v2/user/usage");
        Assert.Equal(200, answer.Status);
        using var document = JsonDocument.Parse(answer.Body);
        var usage = document.RootElement.GetProperty("usage");
        return (usage.GetProperty("currentUsage").GetInt64(), usage.GetProperty("remainingUsage").GetInt64(),
            usage.GetProperty("planLimit").GetInt64(), usage.GetProperty("usageWindow").GetProperty("type").GetString());
    }

    private static IEnumerable<JsonElement> Rows(Answer answer, string list)
    {
        using var document = JsonDocument.Parse(answer.Body);
        return document.RootElement.TryGetProperty(list, out var rows) ? rows.Clone().EnumerateArray().ToArray() : [];
    }

    private async Task RecordAsync(HttpClient http, (string File, string Path)[] routes)
    {
        var folder = Folder();
        Directory.CreateDirectory(folder);
        var failed = new List<string>();
        foreach (var (file, path) in routes)
        {
            var answer = await GetAsync(http, path);
            if (answer.Status == 429 || answer.Remaining == 0 && answer.Limit <= 60)
            {
                // Without a key there are twenty requests a minute.
                await Task.Delay(TimeSpan.FromSeconds(61));
                if (answer.Status == 429) answer = await GetAsync(http, path);
            }
            output.WriteLine($"{file}: {answer.Status}");
            if (Key is not null) Assert.DoesNotContain(Key, answer.Body, StringComparison.Ordinal);
            if (answer.Status is 401 or 429 or >= 500) { failed.Add($"{file} ({answer.Status})"); continue; }
            await File.WriteAllTextAsync(Path.Combine(folder, file + ".json"), answer.Body + "\n", new UTF8Encoding(false));
        }
        Assert.True(failed.Count == 0, "Sem resposta: " + string.Join(", ", failed));
    }

    private static string Folder([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2"));
}

/// What of an answer about news may be in a public repository: the form, the dates, the types and the hosts of the addresses.
/// Any text of a field that is not listed here is replaced by its length.
internal static class NewsRecording
{
    private static readonly HashSet<string> Plain = ["eventType", "scope", "label", "type", "relevance", "sentiment",
        "publishedAt", "updatedAt", "articleWrittenAt", "requestedAt"];
    private static readonly HashSet<string> TestTickers = ["PETR3", "PETR4"];

    public static string WithoutText(string body)
    {
        var root = JsonNode.Parse(body)!;
        Clean(root, "");
        return root.ToJsonString();
    }

    private static void Clean(JsonNode node, string name)
    {
        if (node is JsonObject item)
            foreach (var (key, value) in item.ToArray())
                if (value is JsonValue leaf) item[key] = Safe(leaf, key);
                else if (value is not null) Clean(value, key);
        if (node is JsonArray list)
            for (var i = 0; i < list.Count; i++)
                if (list[i] is JsonValue leaf) list[i] = Safe(leaf, name);
                else if (list[i] is { } child) Clean(child, name);
    }

    private static JsonNode? Safe(JsonValue value, string name)
    {
        if (value.GetValueKind() != JsonValueKind.String) return value.DeepClone();
        var text = value.GetValue<string>();
        if (text.Length == 0 || Plain.Contains(name) && text.Length <= 40) return text;
        if (name is "ticker" or "tickers") return TestTickers.Contains(text) ? text : "TEST3";
        return Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? $"{url.Scheme}://{url.Host}/{text.Length}" : $"texto de {text.Length}";
    }
}
