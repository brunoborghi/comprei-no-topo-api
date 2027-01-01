using System.IO.Compression;
using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Market;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

/// The files of a year appear after it begins, and the last reports of the year before arrive after it ended.
public sealed class OfficialYearsTests
{
    private static DateOnly On(string day) => DateOnly.ParseExact(day, "yyyy-MM-dd");

    [Theory]
    [InlineData("2027-01-01", new[] { 2026, 2027 }, new[] { 2026, 2027 })]
    [InlineData("2027-01-31", new[] { 2026, 2027 }, new[] { 2026, 2027 })]
    [InlineData("2027-02-01", new[] { 2026, 2027 }, new[] { 2027 })]
    [InlineData("2027-03-31", new[] { 2026, 2027 }, new[] { 2027 })]
    [InlineData("2027-04-01", new[] { 2027 }, new[] { 2027 })]
    [InlineData("2027-12-31", new[] { 2027 }, new[] { 2027 })]
    public void TheYearBeforeIsReadWhileItStillChanges(string day, int[] years, int[] cotahist)
    {
        Assert.Equal(years, OfficialYears.Default(On(day)));
        Assert.Equal(cotahist, OfficialYears.Default(On(day)).Where(y => OfficialYears.ReadsCotahist(y, On(day))));
    }

    [Theory]
    [InlineData("2027-01-09", 2027, true, true)]
    [InlineData("2027-01-10", 2027, false, true)]
    [InlineData("2027-02-28", 2027, false, true)]
    [InlineData("2028-02-29", 2028, false, true)]
    [InlineData("2027-03-01", 2027, false, false)]
    [InlineData("2027-01-02", 2026, false, false)]
    public void OnlyTheFileOfTheNewYearMayBeMissingAndForAWhile(string day, int year, bool cotahist, bool cvm)
    {
        Assert.Equal(cotahist, OfficialYears.CotahistMayBeMissing(year, On(day)));
        Assert.Equal(cvm, OfficialYears.CvmMayBeMissing(year, On(day)));
    }

    private sealed class Clock(string day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(On(day).ToDateTime(new TimeOnly(5, 0)), TimeSpan.Zero);
    }

    /// What is not here answers 404, unless it is in Status.
    private sealed class Files : HttpMessageHandler
    {
        public Dictionary<string, (string Name, string Text)[]> Zips { get; } = [];
        public Dictionary<string, HttpStatusCode> Status { get; } = [];
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var file = request.RequestUri!.Segments[^1];
            lock (Asked) Asked.Add(file);
            if (!Zips.TryGetValue(file, out var entries))
                return Task.FromResult(new HttpResponseMessage(Status.GetValueOrDefault(file, HttpStatusCode.NotFound)));
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                foreach (var (name, text) in entries)
                {
                    using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                    writer.Write(text);
                }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stream.ToArray()) });
        }
    }

    private static (string, string)[] Cotahist(int year) => [($"COTAHIST_A{year}.TXT", OfficialSeriesTests.FileContents(year, 123, true))];

    private static (string, string)[] Cvm(int year, string radical) =>
    [
        ("geral.csv", $"CNPJ_Fundo_Classe;Data_Referencia;Codigo_ISIN\n11.111.111/0001-11;{year}-12-01;BR{radical}CTF008\n"),
        ("complemento.csv", $"CNPJ_Fundo_Classe;Data_Referencia;Cotas_Emitidas;Valor_Patrimonial_Cotas;Percentual_Dividend_Yield_Mes\n11.111.111/0001-11;{year}-12-01;1000000;128.52;0.007\n"),
        ("ativo_passivo.csv", $"CNPJ_Fundo_Classe;Data_Referencia;Rendimentos_Distribuir\n11.111.111/0001-11;{year}-12-01;950000.00\n")
    ];

    private static async Task<(JsonElement Body, FirestoreSharedMarketRepository Repo)> Run(Files files, string day, string ticker, bool cotahist, List<int>? years = null)
    {
        var config = new ConfigurationBuilder().Build();
        var db = new FirestoreDbFactory(new FirestoreDbBuilder
        {
            ProjectId = "demo-years-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var http = new StubHttpClientFactory(files);
        var repo = new FirestoreSharedMarketRepository(db);
        var b3 = new B3OfficialMarketDataService(http, cache);
        var market = new MarketProxyService(http, cache, repo, sources: new(() => "yahoo"));
        var routines = new MarketRoutines(new JobReservations(db, config), config, null!, null!, b3, new CvmFiiDividendsService(http), market,
            new OfficialDividendCacheSyncService(repo, b3, market), repo, db, null!, null!, null!, null!, NullLogger<MarketRoutines>.Instance,
            PortfolioReleases.Empty, new Clock(day));
        var outcome = await routines.Official(new([ticker], years, SyncCotahist: cotahist, SyncDividends: false, SyncPtax: false,
            SyncCvmFii: !cotahist, SyncUsCloses: false), default);
        return (outcome.Body, repo);
    }

    private static string[] Pending(JsonElement body) => [.. body.GetProperty("pending").EnumerateArray().Select(p => p.GetString()!)];

    private static string? Status(JsonElement body, string source, int year) => body.GetProperty("partitions").EnumerateArray()
        .Where(p => p.GetProperty("source").GetString() == source && p.GetProperty("year").GetInt32() == year)
        .Select(p => p.TryGetProperty("status", out var s) ? s.GetString() : "read").SingleOrDefault();

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task TheQuotesFileOfTheNewYearIsWaitedForAndTheYearBeforeIsRead()
    {
        var files = new Files();
        files.Zips["COTAHIST_A2025.ZIP"] = Cotahist(2025);

        var (waited, _) = await Run(files, "2026-01-02", "PETR4", cotahist: true);
        Assert.True(waited.GetProperty("synced").GetBoolean());
        Assert.Empty(Pending(waited));
        Assert.Equal(("read", "not_published"), (Status(waited, "cotahist", 2025), Status(waited, "cotahist", 2026)));
        Assert.Equal(1, waited.GetProperty("cotahistTickersSynced").GetInt32());

        // After the first sessions the file exists, and its absence is a failure.
        Assert.Equal(["cotahist/2026"], Pending((await Run(files, "2026-01-10", "PETR4", cotahist: true)).Body));
        // In February the big file of the year before is not downloaded again.
        files.Asked.Clear();
        await Run(files, "2026-02-02", "PETR4", cotahist: true);
        Assert.Equal(["COTAHIST_A2026.ZIP"], files.Asked);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task AnotherFailureInTheSameDaysIsStillPending()
    {
        var files = new Files { Status = { ["COTAHIST_A2026.ZIP"] = HttpStatusCode.ServiceUnavailable, ["inf_mensal_fii_2026.zip"] = HttpStatusCode.ServiceUnavailable } };
        files.Zips["COTAHIST_A2025.ZIP"] = Cotahist(2025);
        files.Zips["inf_mensal_fii_2025.zip"] = Cvm(2025, "HGRU");
        Assert.Equal(["cotahist/2026"], Pending((await Run(files, "2026-01-02", "PETR4", cotahist: true)).Body));
        Assert.Equal(["cvm/2026"], Pending((await Run(files, "2026-01-02", "HGRU11", cotahist: false)).Body));

        // A file without the tables is not a file without reports.
        files.Zips["inf_mensal_fii_2026.zip"] = [("outro.csv", "")];
        Assert.Equal(["cvm/2026"], Pending((await Run(files, "2026-01-02", "HGRU11", cotahist: false)).Body));

        // The year before has to be there.
        var none = new Files();
        Assert.Equal(["cotahist/2025"], Pending((await Run(none, "2026-01-02", "PETR4", cotahist: true)).Body));
        Assert.Equal(["cvm/2025"], Pending((await Run(none, "2026-01-02", "HGRU11", cotahist: false)).Body));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task TheReportsOfDecemberArriveInTheFileOfTheYearBefore()
    {
        var files = new Files();
        files.Zips["inf_mensal_fii_2025.zip"] = Cvm(2025, "HGRU");

        var (body, repo) = await Run(files, "2026-01-20", "HGRU11", cotahist: false);
        Assert.Empty(Pending(body));
        Assert.Equal("not_published", Status(body, "cvm", 2026));
        Assert.StartsWith("2025-12", Assert.Single((await repo.ReadDividendBaseAsync("HGRU11", default))!.Events).ExDate, StringComparison.Ordinal);

        // The file begins with the funds that reported first.
        files.Zips["inf_mensal_fii_2026.zip"] = Cvm(2026, "BTLG");
        body = (await Run(files, "2026-02-16", "HGRU11", cotahist: false)).Body;
        Assert.Empty(Pending(body));
        Assert.Equal("no_reports", Status(body, "cvm", 2026));
        Assert.Equal(["cvm/2026"], Pending((await Run(files, "2026-03-02", "HGRU11", cotahist: false)).Body));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_DIVIDENDS")]
    public async Task YearsInTheRequestAreTheOnlyOnesRead()
    {
        var files = new Files();
        files.Zips["COTAHIST_A2024.ZIP"] = Cotahist(2024);
        var (body, _) = await Run(files, "2026-02-02", "PETR4", cotahist: true, years: [2024]);
        Assert.Empty(Pending(body));
        Assert.Equal(["COTAHIST_A2024.ZIP"], files.Asked);
    }
}
