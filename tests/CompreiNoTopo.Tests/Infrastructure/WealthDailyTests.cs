using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace CompreiNoTopo.Tests.Infrastructure;

public partial class PortfolioOperationTests
{
    private const string Wealth = Base + "wealth-daily";

    private sealed class WealthReader(Func<string, WealthDailySeries?> read) : IPortfolioOverview
    {
        public List<string> Owners { get; } = [];
        public Task<WealthDailySeries?> ReadWealthDailyAsync(string owner, CancellationToken ct)
        {
            Owners.Add(owner);
            return Task.FromResult(read(owner));
        }
        public Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
        public Task<PortfolioPositionPage> ReadPositionsAsync(string owner, long revision, int size, string? after, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
    }

    private static WebApplicationFactory<Program> WealthHost(WealthReader reader) =>
        Host(services => services.AddSingleton<IPortfolioOverview>(reader));

    // One point a day, weekends included, so that the period can be counted.
    private static WealthDailySeries Calendar(string owner, int days = 500)
    {
        var last = new DateOnly(2025, 6, 30);
        var points = Enumerable.Range(0, days).Select(i => last.AddDays(i - days + 1).ToString("yyyy-MM-dd"))
            .Select((day, i) => new WealthDailyPoint(day, 1000 + i, i == 0 ? 1000 : 0, i % 2 == 1, i == 0)).ToList();
        return new(owner, 7, points[0].Date, points[^1].Date, points);
    }

    [Fact]
    public async Task WealthDailyRefusesTheWrongCallerBeforeAnythingIsRead()
    {
        var reader = new WealthReader(owner => Calendar(owner));
        using var host = WealthHost(reader);
        using var anonymous = host.CreateClient();
        using var expired = Bearer(host, "user@test.com", minutes: -1);
        using var stranger = Bearer(host, "stranger@test.com");
        using var market = Bearer(host, "user@test.com", "market:read");
        using var allowed = Bearer(host, "user@test.com", "portfolio:read");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Wealth)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await expired.GetAsync(Wealth)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(Wealth)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await market.GetAsync(Wealth)).StatusCode);
        Assert.Empty(reader.Owners);
        Assert.Equal(HttpStatusCode.OK, (await allowed.GetAsync(Wealth)).StatusCode);
        Assert.Single(reader.Owners);
    }

    [Fact]
    public async Task WealthDailyHolderComesFromThePrincipalAndAForeignSeriesIsRefused()
    {
        var reader = new WealthReader(_ => Calendar("user@test.com"));
        using var host = WealthHost(reader);
        using var user = Client(host);
        using var other = Client(host, "admin@test.com");
        // The access matrix refuses another holder in the query. Any other name for it is not read.
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(Wealth + "?ownerId=admin@test.com")).StatusCode);
        Assert.Empty(reader.Owners);
        Assert.Equal(HttpStatusCode.OK, (await user.GetAsync(Wealth + "?uid=admin@test.com")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await other.GetAsync(Wealth)).StatusCode);
        Assert.Equal(["user@test.com", "admin@test.com"], reader.Owners);
    }

    [Theory]
    [InlineData("?from=2025-6-01")]
    [InlineData("?to=30/06/2025")]
    [InlineData("?from=2025-02-30")]
    [InlineData("?from=")]
    [InlineData("?from=2025-06-02&to=2025-06-01")]
    [InlineData("?from=2025-06-01&from=2025-06-02")]
    public async Task WealthDailyRejectsAnInvalidPeriodWithoutReading(string query)
    {
        var reader = new WealthReader(owner => Calendar(owner));
        using var host = WealthHost(reader);
        using var client = Client(host);
        using var response = await client.GetAsync(Wealth + query);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_wealth_period", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.Empty(reader.Owners);
    }

    [Theory]
    [InlineData("", "2024-06-26", "2025-06-30", 370)]
    [InlineData("?from=2025-06-01&to=2025-06-10", "2025-06-01", "2025-06-10", 10)]
    [InlineData("?from=2025-06-29", "2025-06-29", "2025-06-30", 2)]
    [InlineData("?to=2024-03-01", "2024-02-17", "2024-03-01", 14)]
    [InlineData("?from=2024-01-01&to=2026-01-01", "2024-02-17", "2025-06-30", 500)]
    public async Task WealthDailyReturnsThePeriodInclusive(string query, string first, string last, int count)
    {
        var reader = new WealthReader(owner => Calendar(owner));
        using var host = WealthHost(reader);
        using var client = Client(host);
        using var response = await client.GetAsync(Wealth + query);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl!.Private && response.Headers.CacheControl.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(["revision", "from", "through", "days", "unavailable"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(7, body.GetProperty("revision").GetInt64());
        // The bounds of the stored series, whatever the period asked.
        Assert.Equal("2024-02-17", body.GetProperty("from").GetString());
        Assert.Equal("2025-06-30", body.GetProperty("through").GetString());
        Assert.False(body.GetProperty("unavailable").GetBoolean());
        var days = body.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal(count, days.Count);
        Assert.Equal((first, last), (days[0].GetProperty("date").GetString(), days[^1].GetProperty("date").GetString()));
        Assert.Equal(["date", "balanceBrl", "netFlowBrl", "estimated", "adjusted"], days[0].EnumerateObject().Select(p => p.Name));
        Assert.Single(reader.Owners);
    }

    [Fact]
    public async Task WealthDailyPeriodOutsideTheSeriesIsEmptyButAvailable()
    {
        using var host = WealthHost(new(owner => Calendar(owner)));
        using var client = Client(host);
        var body = await client.GetFromJsonAsync<JsonElement>(Wealth + "?from=2026-01-01&to=2026-01-31");
        Assert.Equal(0, body.GetProperty("days").GetArrayLength());
        Assert.False(body.GetProperty("unavailable").GetBoolean());
    }

    [Fact]
    public async Task WealthDailyWithoutASeriesIsNotAnErrorAndAnOutageIsNotAnEmptySeries()
    {
        using var host = WealthHost(new(_ => null));
        using var client = Client(host);
        var text = await client.GetStringAsync(Wealth);
        Assert.Equal("{\"revision\":null,\"from\":null,\"through\":null,\"days\":[],\"unavailable\":true}", text);
        using var down = WealthHost(new(_ => throw new FirestoreUnavailableException("synthetic")));
        using var second = Client(down);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await second.GetAsync(Wealth)).StatusCode);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS", null)]
    public async Task WealthDailyIsPublishedWithTheSummaryAndNeverOutlivesIt()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-wealth-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        const string uid = "user@test.com";
        var user = db.Collection("users").Document(uid);
        await user.Collection("transactions").Document("row").SetAsync(new
        {
            ownerId = uid,
            date = "2025-01-30",
            group = "Negociação",
            type = "Compra",
            ticker = "SYNA3",
            assetClass = "Ações BR",
            currency = "BRL",
            status = "Confirmado",
            quantity = 10,
            unitPrice = 10,
            totalBrl = 100
        });
        var repo = new FirestorePortfolioRepository(db, retention: () => 7);
        using var host = Host(repo);
        using var client = Client(host);
        using var other = Client(host, "admin@test.com");
        var consolidated = user.Collection("consolidated");
        Task<DocumentSnapshot> Stored() => consolidated.Document("wealthDaily").GetSnapshotAsync();
        Task<JsonElement> Read() => client.GetFromJsonAsync<JsonElement>(Wealth);
        async Task Publish(Func<PortfolioConsolidatedSummary, PortfolioConsolidatedSummary>? change = null)
        {
            var basis = await repo.ReadCompleteAsync(uid, default);
            var end = new DateOnly(2025, 2, 3);
            var market = new ConsolidationMarketContext(DailyBrlPrices: new Dictionary<(string, DateOnly), decimal>
            {
                [("SYNA3", new(2025, 1, 30))] = 10,
                [("SYNA3", new(2025, 1, 31))] = 12,
                [("SYNA3", end)] = 9
            });
            var assets = PortfolioConsolidationEngine.ConsolidatePositions(TestConsolidation.Time, uid, basis.Transactions);
            var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, basis.Transactions, [], end, market);
            await repo.PublishProjectionAsync(basis, assets, change?.Invoke(summary) ?? summary, null, default);
        }

        Assert.True((await Read()).GetProperty("unavailable").GetBoolean());
        await Publish();
        var document = await Stored();
        var saved = await consolidated.Document("summary").GetSnapshotAsync();
        Assert.Equal(saved.UpdateTime, document.UpdateTime);
        Assert.Equal(saved.GetValue<long>("projectionRevision"), document.GetValue<long>("projectionRevision"));
        Assert.Equal(["adjusted", "balanceBrl", "days", "estimated", "from", "netFlowBrl", "ownerId", "projectionRevision", "through"],
            document.ToDictionary().Keys.Order(StringComparer.Ordinal));
        var body = await Read();
        Assert.Equal(1, body.GetProperty("revision").GetInt64());
        Assert.Equal([100, 120, 90], body.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("balanceBrl").GetDouble()));
        Assert.Equal([100, 0, 0], body.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("netFlowBrl").GetDouble()));
        Assert.True((await other.GetFromJsonAsync<JsonElement>(Wealth)).GetProperty("unavailable").GetBoolean());

        // The indicators survive the trip and reach the portfolio.
        var summary = (await client.GetFromJsonAsync<JsonElement>(Base)).GetProperty("consolidatedSummary");
        Assert.Equal("2025-01-31", summary.GetProperty("wealthPeak").GetProperty("date").GetString());
        Assert.Equal(-25, summary.GetProperty("maxDrawdown").GetProperty("pct").GetDouble(), 9);
        Assert.Equal(-25, summary.GetProperty("fromPeakPct").GetDouble(), 9);
        Assert.False(summary.TryGetProperty("wealthDailyUnavailable", out _));
        Assert.Empty((await repo.ReadCompleteAsync(uid, default)).ConsolidatedSummary!.Returns!.DailyTwr!.Days ?? []);

        // A new product carries the projection forward without a recalculation. So does the series.
        var basis = await repo.ReadCompleteAsync(uid, default);
        var product = new CustomProduct("product-1", uid, "SYN", "Synthetic", "Renda Fixa", "Bank", "prefixado", 10);
        await repo.CreateAsync(basis, product, new OperationReceipt("operation-1", CreateProductHandler.Action, "confirmed",
            product.Id, basis.Coverage!.Revision + 1, 0, DateTimeOffset.UtcNow, "signature"), default);
        Assert.Equal(basis.Coverage.Revision + 1, (await Read()).GetProperty("revision").GetInt64());

        // Above the limit the publication goes through without the series, and the old one leaves with it.
        await Publish(s => s with
        {
            Returns = s.Returns! with
            {
                DailyTwr = s.Returns.DailyTwr! with
                {
                    Days = [.. Enumerable.Range(0, 20_000).Select(i => new WealthDay(new DateOnly(1950, 1, 1).AddDays(i), 1234567.891m + i, 0, false, false))]
                }
            }
        });
        Assert.False((await Stored()).Exists);
        Assert.True((await Read()).GetProperty("unavailable").GetBoolean());
        summary = (await client.GetFromJsonAsync<JsonElement>(Base)).GetProperty("consolidatedSummary");
        Assert.True(summary.GetProperty("wealthDailyUnavailable").GetBoolean());

        await Publish();
        Assert.True((await Stored()).Exists);
        Assert.False((await consolidated.Document("summary").GetSnapshotAsync()).ContainsField("wealthDailyUnavailable"));
        // Without daily returns there is no series to publish.
        await Publish(s => s with { Returns = s.Returns! with { DailyTwr = null }, WealthPeak = null, MaxDrawdown = null, FromPeakPct = null });
        Assert.False((await Stored()).Exists);

        await Publish();
        var before = (await repo.ReadCompleteAsync(uid, default)).RequireCurrent();
        await repo.ResetPortfolioCollectionsAsync(before, default);
        Assert.False((await Stored()).Exists);
        // The copy does not hold the series. The next reconciliation writes it again.
        await repo.RestoreAsync(uid, before.Coverage!.ResetPreview!, default);
        Assert.True((await Read()).GetProperty("unavailable").GetBoolean());
        await Publish();
        Assert.False((await Read()).GetProperty("unavailable").GetBoolean());
    }
}

public class WealthDailyDocumentTests(ITestOutputHelper output)
{
    // Business days only, with balances of the length a real calculation produces.
    private static List<WealthDay> Series(int count)
    {
        var days = new List<WealthDay>();
        for (var day = new DateOnly(2016, 1, 4); days.Count < count; day = day.AddDays(1))
            if (FixedIncomeYieldEngine.IsBusinessDay(day))
                days.Add(new(day, 500_000m + days.Count * 123.456789012345m, days.Count % 20 == 0 ? 1234.56m : 0,
                    days.Count % 10 == 3, days.Count % 250 == 249));
        return days;
    }

    // What Firestore hands back: long, double and lists of object.
    private static Dictionary<string, object> Stored(Dictionary<string, object> fields) => fields.ToDictionary(p => p.Key, p => p.Value switch
    {
        IEnumerable<int> numbers => numbers.Select(n => (object)(long)n).ToList(),
        IEnumerable<double> numbers => numbers.Select(n => (object)n).ToList(),
        var value => value
    });

    [Fact]
    public void TenYearsOfDaysFitWellBelowTheLimitAndComeBackIntact()
    {
        var days = Series(2500);
        var fields = FirestorePortfolioRepository.EncodeWealthDaily("owner", 9, days)!;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields).Length;
        output.WriteLine($"2500 days: {bytes} bytes");
        Assert.InRange(bytes, 1, 150_000);
        var read = FirestorePortfolioRepository.DecodeWealthDaily(Stored(fields), "owner")!;
        Assert.Equal(("owner", 9L, "2016-01-04", days[^1].Date.ToString("yyyy-MM-dd")), (read.OwnerId, read.Revision, read.From, read.Through));
        Assert.Equal(days.Select(d => new WealthDailyPoint(d.Date.ToString("yyyy-MM-dd"), (double)d.BalanceBrl, (double)d.NetFlowBrl,
            d.Estimated, d.Adjusted)), read.Days);
    }

    [Fact]
    public void ASeriesAboveTheLimitOrWithoutDaysIsNotEncoded()
    {
        Assert.Null(FirestorePortfolioRepository.EncodeWealthDaily("owner", 1, Series(20_000)));
        Assert.Null(FirestorePortfolioRepository.EncodeWealthDaily("owner", 1, []));
    }

    [Fact]
    public void ADocumentOfAnotherHolderOrWithUnevenListsIsRefused()
    {
        var fields = Stored(FirestorePortfolioRepository.EncodeWealthDaily("owner", 1, Series(3))!);
        Assert.Throws<PortfolioConflictException>(() => FirestorePortfolioRepository.DecodeWealthDaily(fields, "other"));
        fields["balanceBrl"] = new List<object> { 1d };
        Assert.Throws<PortfolioConflictException>(() => FirestorePortfolioRepository.DecodeWealthDaily(fields, "owner"));
    }
}
