using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Xunit.Abstractions;

namespace CompreiNoTopo.Tests.Infrastructure;

public class InvestorFlowTests(ITestOutputHelper log)
{
    private static readonly DateOnly Friday = new(2026, 12, 18);
    private static readonly DateOnly Monday = new(2026, 12, 21);

    private static JsonElement Bulletin(string date, int foreignSales = 1100) => JsonSerializer.SerializeToElement(new
    {
        status = 4,
        table = new
        {
            name = "SharesInvesVolum",
            columns = new[] { "Tipos de investidores", "Compras (R$) mil", "Participação (%)", "Vendas (R$) mil" }
                .Select(friendlyName => new { friendlyName }),
            texts = new[] { new { textPt = $"Dados acumulados do início do mês até o dia {date}." } },
            values = new object[][]
            {
                ["Institucionais", 540, 1.4, 500],
                ["Instituições Financeiras", 520, 1.2, 500],
                ["Investidores Individuais", 510, 1.1, 500],
                ["Investidor Estrangeiro", 1000, 20.7, foreignSales],
                ["Outros", 530, 1.3, 500]
            }
        }
    });

    private sealed class CalendarProbe(bool denied) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, false)
        {
            BaseAddress = new Uri("https://bdi.example.test/")
        };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(denied ? new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
                    : new HttpResponseMessage
                    {
                        Content = System.Net.Http.Json.JsonContent.Create(new[]
                    {
                        "2026-12-17","2026-12-18","2026-12-21","2026-12-22","2026-12-23","2026-12-24"
                    })
                    });
            var issue = request.RequestUri!.Segments[2].Trim('/');
            var result = issue switch
            {
                "2026-12-23" => Bulletin("21/12/2026"),
                "2026-12-22" => Bulletin("18/12/2026"),
                _ => JsonSerializer.SerializeToElement(new
                {
                    status = 3,
                    table = new
                    {
                        name = "SharesInvesVolum",
                        values = Array.Empty<object>(),
                        texts = new[] { new { textPt = "Dados acumulados do início do mês até o dia 22/12/2026." } }
                    }
                })
            };
            return Task.FromResult(new HttpResponseMessage { Content = System.Net.Http.Json.JsonContent.Create(result) });
        }
    }

    [Fact]
    public async Task ForbiddenCalendarStopsBeforeBulletinsAndAnEmptyEditionDoesNotAdvanceTheSession()
    {
        var day = new DateOnly(2026, 12, 26);
        using var denied = new CalendarProbe(true);
        var failure = await Assert.ThrowsAsync<HttpRequestException>(
            () => new B3InvestorFlow(denied).FetchAsync(day, "2026-12-21", default));
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, failure.StatusCode);
        Assert.Contains("calendar", failure.Message);
        Assert.Equal(1, denied.Calls);

        using var available = new CalendarProbe(false);
        var points = await new B3InvestorFlow(available).FetchAsync(day, "2026-12-21", default);
        Assert.Equal("2026-12-21", Assert.Single(points).Date);
        Assert.Equal(5, available.Calls);
    }

    [Fact]
    public void ReadsEffectiveDateAndRejectsUnbalancedOrFutureReports()
    {
        var issue = Monday.AddDays(2);
        var row = B3InvestorFlow.Parse(Bulletin("21/12/2026"), issue);
        Assert.Equal(new B3InvestorFlow.Balance(Monday, -100, 40, 10, 50), row);
        Assert.Null(B3InvestorFlow.Parse(Bulletin("21/12/2026", 999), issue));
        Assert.Null(B3InvestorFlow.Parse(Bulletin("24/12/2026"), issue));
    }

    [Fact]
    public void DifferencesAdjacentSessionsOnlyAndResetsOnFirstSessionOfMonth()
    {
        B3InvestorFlow.Balance a = new(Friday, -16145878, 9273654, 5557350, 1314874);
        B3InvestorFlow.Balance b = new(Monday, -16553842, 9446151, 5539441, 1568249);
        var point = Assert.Single(B3InvestorFlow.Daily([b, a, b], [Friday, Monday]));
        Assert.Equal(-407.964, point.ForeignMn);
        Assert.Equal(172.497, point.InstitutionalMn);
        Assert.Equal(-17.909, point.IndividualMn);
        Assert.Empty(B3InvestorFlow.Daily([a, b with { Day = Monday.AddDays(1) }], [Friday, Monday, Monday.AddDays(1)]));
        var first = new DateOnly(2026, 12, 1);
        var opening = Assert.Single(B3InvestorFlow.Daily([a with { Day = first, Foreign = -708420 }], [first.AddDays(-1), first]));
        Assert.Equal(-708.42, opening.ForeignMn);
    }

    [Fact]
    public void RecognizesDocumentedFieldsWithoutFillingMissingValues()
    {
        var data = JsonSerializer.Deserialize<List<JsonElement>>("""
            [{"date":"2025-02-03","foreigners":-10,"institutional":3,"individuals":2,"financial_institutions":4,"other":1},
             {"date":"2025-02-04","foreigners":-1,"institutional":null,"individuals":1,"other":0}]
            """);
        Assert.Equal(new InvestorFlowPoint("2025-02-03", -10, 3, 2, 5), Assert.Single(DadosDeMercadoService.ParseFlow(data!)));
    }

    [Fact]
    public void NewSessionClosesOnlyItsOwnGap()
    {
        FlowHistory history = new() { MissingSessions = ["2025-11-28", "2025-12-01"] };
        var saved = history.Merge("b3_bdi", [new("2025-12-01", 1, -2, 1, 0)], "first")
            .Merge("b3_bdi", [], "second");
        Assert.Equal("2025-11-28", Assert.Single(saved.MissingSessions));
    }

    [Fact]
    public void BackfillKeepsOfficialRevisionsAndOutageKeepsTimestamp()
    {
        InvestorFlowPoint p = new("2025-12-01", 1, -2, 1, 0);
        var saved = new FlowHistory().Merge("b3_bdi", [p], "first")
            .Merge("dump", [p with { Date = "2025-11-28" }, p with { ForeignMn = 9 }], "second")
            .Merge("b3_bdi", [p with { ForeignMn = 2 }], "third")
            .Merge("b3_bdi", [], "fourth");
        Assert.True(saved.Retained);
        Assert.Equal("third", saved.UpdatedAt);
        Assert.Equal(2, saved.Sessions.Count);
        Assert.Equal(2, saved.Sessions.Last().ForeignMn);
    }

    private sealed class ClientFactory(bool connected) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            if (!connected) throw new HttpRequestException("offline");
            return new HttpClient
            {
                BaseAddress = new Uri("https://arquivos.b3.com.br/bdi/table/"),
                Timeout = TimeSpan.FromSeconds(15)
            };
        }
    }

    [Trait("Category", "Integration"), Trait("Suite", "Optional")]
    [IntegrationFact("TEST_BDI_LIVE")]
    public async Task LiveBulletinsSurviveColdStartAndFailedRefresh()
    {
        Assert.Equal("127.0.0.1:18647", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-bdi-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var store = new FirestoreInvestorFlowStore(new FirestoreDbFactory(db));
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var online = new ClientFactory(true);
        var api = new DadosDeMercadoService(online, memory, store, new B3InvestorFlow(online));
        var history = await api.SyncInvestorFlowAsync(default);
        Assert.NotEmpty(history.Sessions);
        Assert.Equal("b3_bdi", history.Sessions.Last().Source);
        log.WriteLine($"BDI {history.Sessions.Count} sessions {history.Sessions.First().Date} to {history.Latest}");
        var refreshed = await api.SyncInvestorFlowAsync(default);
        Assert.False(refreshed.Retained);
        Assert.Equal(history.Sessions, refreshed.Sessions);
        Assert.Equal(history.UpdatedAt, refreshed.UpdatedAt);
        using var cold = new MemoryCache(new MemoryCacheOptions());
        var offline = new ClientFactory(false);
        var restored = new DadosDeMercadoService(offline, cold, store, new B3InvestorFlow(offline));
        foreach (var range in new[] { "30d", "12m", "5y" })
        {
            var payload = await restored.GetInvestorFlowAsync(range, default);
            Assert.NotEmpty(payload.Series);
            Assert.Equal(history.Sessions.Count, payload.SessionCount);
            Assert.Equal(history.Latest, payload.ReferenceDate);
            Assert.Equal(history.UpdatedAt, payload.UpdatedAt);
            log.WriteLine($"{range}: {payload.Series.Count} / {payload.TotalsMn.ForeignMn}");
        }
        var retained = await restored.SyncInvestorFlowAsync(default);
        Assert.True(retained.Retained);
        Assert.Equal(history.Sessions, retained.Sessions);
        Assert.Equal(history.UpdatedAt, retained.UpdatedAt);
        Assert.True((await store.ReadAsync(default)).Retained);
        var recovered = await store.SaveAsync("b3_bdi",
            history.Sessions.Select(s => s.Point()).ToList(), DateTimeOffset.UtcNow, default);
        Assert.False(recovered.Retained);
        Assert.Equal(history.UpdatedAt, recovered.UpdatedAt);
    }
}
