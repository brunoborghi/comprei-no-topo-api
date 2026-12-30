using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class MarketEvidenceCoverageTests
{
    [Fact]
    public async Task OnlyTheTickerWithoutAHistoryIsIncomplete()
    {
        var market = new InMemorySharedMarketRepository();
        await market.SaveCachedCorporateEventsAsync("AAAA3", [new("e", "AAAA3", "dividend", "2025-01-10", "2025-01-20", 1, null, null, null,
            "BRL", "b3", "Dividendo", RecordDate: new(2025, 1, 9))], default);
        PortfolioTransaction Buy(string ticker) => new(ticker, "u", "2025-01-02", "Negociação", "Compra", ticker, "Ações BR",
            10, 10, 100, 0, "Confirmado", "");
        var snapshot = new PortfolioSnapshot("u", [], [Buy("AAAA3"), Buy("BBBB3")], [], [], [], [], "");
        var context = await new MarketEvidenceReader(market, null!).ReadMarketAsync(snapshot, default);
        Assert.Equal(["BBBB3"], context.IncomeUnavailable!);
    }
}
