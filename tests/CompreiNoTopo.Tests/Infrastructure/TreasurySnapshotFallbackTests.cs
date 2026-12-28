using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Market;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class TreasurySnapshotFallbackTests
{
    private sealed class Source : HttpMessageHandler, IHttpClientFactory
    {
        public string? Csv;
        public HttpClient CreateClient(string name) => new(this, false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Csv != null && request.RequestUri!.Host.Contains("tesourotransparente")
                ? Task.FromResult(new HttpResponseMessage { Content = new StringContent(Csv) })
                : throw new HttpRequestException();
    }

    private static SharedMarketSnapshot Saved(TimeSpan age) => new("treasury", "tesouro_transparente_ckan",
        new()
        {
            ["basis"] = "redemption.v1",
            ["unitPrices"] = new Dictionary<string, object> { ["TESOURO-IPCA45"] = 1300.5 }
        }, 1, "system", (DateTimeOffset.UtcNow - age).ToString("O"));

    private static async Task<(IReadOnlyDictionary<string, double> Prices, int Writes)> Read(TimeSpan age, string? csv = null)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var source = new Source { Csv = csv };
        var market = new InMemorySharedMarketRepository { Snapshot = Saved(age) };
        var prices = await new TreasuryPriceService(source, cache, null!, market).GetSecondaryMarketUnitPricesAsync(default);
        return (prices, market.SnapshotWrites);
    }

    [Fact]
    public async Task RecentSnapshotPricesTheBondWhenTheOfficialSourcesDoNotAnswer()
    {
        var (prices, writes) = await Read(TimeSpan.FromDays(2));
        Assert.Equal(1300.5, prices["TESOURO-IPCA45"]);
        // An old answer is never published again as if it were new.
        Assert.Equal(0, writes);

        Assert.Empty((await Read(TimeSpan.FromDays(8))).Prices);
    }

    [Fact]
    public async Task OfficialAnswerReplacesTheOldSnapshot()
    {
        var day = DateTime.UtcNow.ToString("dd/MM/yyyy");
        var (prices, writes) = await Read(TimeSpan.FromDays(2),
            "Tipo Titulo;Data Vencimento;Data Base;Taxa Compra Manha;Taxa Venda Manha;PU Compra Manha;PU Venda Manha;PU Base Manha\n" +
            $"Tesouro IPCA+;15/05/2045;{day};7,0;7,1;1410,00;1400,00;1399,00\n");
        Assert.Equal(1400, prices["TESOURO-IPCA45"]);
        Assert.Equal(1, writes);
    }
}
