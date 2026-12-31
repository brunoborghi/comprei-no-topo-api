using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Intelligence;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Tests.Settings;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The bonds on sale when the official file does not answer.
public sealed class BrapiTreasuryTests : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Net _net = new();

    public void Dispose()
    {
        _cache.Dispose();
        _net.Dispose();
    }

    private sealed class Net : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Brapi { get; } = [];
        public string? Csv { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string List { get; set; } = """{"results":[{"symbol":"tesouro-selic-01032031"}]}""";
        public string Indicators { get; set; } = Recorded();
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "brapi.dev")
                return Csv is null ? throw new HttpRequestException() : Task.FromResult(new HttpResponseMessage { Content = new StringContent(Csv) });
            lock (Brapi) Brapi.Add(uri.AbsolutePath["/api/v2/".Length..] + Uri.UnescapeDataString(uri.Query));
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(uri.AbsolutePath.EndsWith("/list", StringComparison.Ordinal) ? List : Indicators, Encoding.UTF8, "application/json")
            });
        }

        private static string Recorded([CallerFilePath] string source = "") =>
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "Fixtures", "brapi", "v2", "treasury-indicators.selic-2031.json"));
    }

    private DadosDeMercadoService Service(string? primary = null, LiveSettings? live = null) =>
        new(_net, _cache, brapi: new(_net, new BrapiBudget(_cache, null), () => "test-key"), settings: live?.Settings,
            sources: new MarketSourcePolicy(() => primary));

    [Fact]
    public async Task TheBondsComeFromBrapiWithItsNameAndTheirOwnDate()
    {
        var treasury = await Service().GetTreasuryAsync(default);

        Assert.Equal(("brapi", (string?)null), (treasury.Source, treasury.Reason));
        var bond = Assert.Single(treasury.Bonds);
        Assert.Equal(("gov-td-tesouro-selic-2031-03-01", "Tesouro Selic 2031", "Selic", "2031-03-01", "SELIC + 0,11%"),
            (bond.Id, bond.Name, bond.Category, bond.MaturityDate, bond.AnnualRateLabel));
        Assert.Equal((0.11, 20513.52, "buy", "SELIC"), (bond.AnnualRatePct, bond.UnitPriceBrl, bond.PriceKind, bond.Indexer));
        Assert.Equal(("brapi", "daily", "2026-12-28"), (bond.Provenance!.Source, bond.Provenance.Frequency, bond.Provenance.ReferenceDate));
        Assert.Equal(["treasury/list?page=1&limit=100", "treasury/indicators?symbols=tesouro-selic-01032031"], _net.Brapi);
        Assert.False(JsonSerializer.SerializeToElement(treasury, JsonSerializerOptions.Web).TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task TheOfficialFileIsStillTheFirstAndBrapiIsNotAsked()
    {
        var day = DateTime.UtcNow.ToString("dd/MM/yyyy");
        _net.Csv = "Tipo Titulo;Data Vencimento;Data Base;Taxa Compra Manha;Taxa Venda Manha;PU Compra Manha;PU Venda Manha;PU Base Manha\n" +
            $"Tesouro Selic;01/03/2031;{day};0,11;0,12;20513,52;20494,47;20494,47\n";
        var bond = Assert.Single((await Service().GetTreasuryAsync(default)).Bonds);
        // The same bond has the same id in both.
        Assert.Equal(("gov-td-tesouro-selic-2031-03-01", "tesouro_transparente"), (bond.Id, bond.Provenance!.Source));
        Assert.Empty(_net.Brapi);
    }

    [Fact]
    public async Task WithoutAnySourceTheListIsEmptyAndSaysWhy()
    {
        _net.Status = HttpStatusCode.BadGateway;
        var treasury = await Service().GetTreasuryAsync(default);
        Assert.Equal(("unavailable", "source_unavailable"), (treasury.Source, treasury.Reason));
        Assert.Empty(treasury.Bonds);
    }

    [Theory]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"results":[]}""")]
    public async Task AListInAnotherShapeOrEmptyIsNotAnAnswer(string list)
    {
        _net.List = list;
        Assert.Equal("source_unavailable", (await Service().GetTreasuryAsync(default)).Reason);
        Assert.Single(_net.Brapi);
    }

    [Fact]
    public async Task ABondThatIsNotOnSaleOrIsOfAnotherDayIsLeftOut()
    {
        static string Row(string symbol, string type, string indexer, string day, string price) =>
            $$"""{"symbol":"{{symbol}}","bondType":"{{type}}","indexer":"{{indexer}}","maturityDate":"2035-05-15","baseDate":"{{day}}","buyRate":7.26,"buyPrice":{{price}}}""";
        _net.Indicators = "{\"results\":[" + string.Join(',', Row("a", "Tesouro IPCA+", "ipca", "2026-12-29", "2341.7"), Row("b", "Tesouro IGPM+", "igpm", "2026-12-29", "900"),
            Row("c", "Tesouro Prefixado", "prefixado", "2026-12-28", "700"), Row("d", "Tesouro Prefixado", "prefixado", "2026-12-29", "0")) + "]}";
        Assert.Equal("IPCA + 7,26%", Assert.Single((await Service().GetTreasuryAsync(default)).Bonds).AnnualRateLabel);
    }

    [Fact]
    public async Task TheAnswerOfBrapiIsKeptForHours()
    {
        var service = Service();
        await service.GetTreasuryAsync(default);
        _cache.Remove("ddm:treasury");
        await service.GetTreasuryAsync(default);
        Assert.Equal(2, _net.Brapi.Count);
    }

    [Fact]
    public async Task TheOlderOrderDoesNotAskBrapiAndHasNoFixedTable()
    {
        var treasury = await Service("yahoo").GetTreasuryAsync(default);
        Assert.Equal("source_unavailable", treasury.Reason);
        Assert.Empty(treasury.Bonds);
        Assert.Empty(_net.Brapi);
    }

    [Fact]
    public async Task TheSourceTurnedOffIsAnotherReason()
    {
        var live = new LiveSettings();
        live.Set("market.disabledAdapters", new object[] { "treasury" });
        var treasury = await Service(live: live).GetTreasuryAsync(default);
        Assert.Equal("source_disabled", treasury.Reason);
        Assert.Empty(treasury.Bonds);
        Assert.Empty(_net.Brapi);
    }
}
