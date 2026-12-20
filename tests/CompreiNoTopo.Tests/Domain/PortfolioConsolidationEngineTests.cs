using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class PortfolioConsolidationEngineTests
{
    [Fact]
    public void SanitizeDocId_ReplacesInvalidCharsAndTruncatesTo64()
    {
        var raw = "PETR4.SA/2026:compra@" + new string('x', 80);
        var sanitized = PortfolioConsolidationEngine.SanitizeDocId(raw);

        Assert.Equal(64, sanitized.Length);
        Assert.DoesNotContain(".", sanitized);
        Assert.DoesNotContain("/", sanitized);
        Assert.DoesNotContain(":", sanitized);
        Assert.DoesNotContain("@", sanitized);
    }

    [Fact]
    public void ConsolidatePositions_ComputesWeightedAverageAndPartialSale()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "ITUB4", "Ações BR", 100, 30.0, 3000.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2026-02-10", "Negociação", "Compra", "ITUB4", "Ações BR", 100, 40.0, 4000.0, 0, "Confirmado", ""),
            new("tx3", "uid-1", "2026-03-10", "Negociação", "Venda", "ITUB4", "Ações BR", 50, 45.0, 2250.0, 0, "Confirmado", "")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions("uid-1", txs);

        var itub = Assert.Single(assets);
        Assert.Equal("ITUB4", itub.Ticker);
        Assert.Equal(150, itub.Quantity);
        Assert.Equal(35.0, itub.AvgPrice, precision: 2);
        Assert.Equal(5250.0, itub.InvestedBrl, precision: 2);
    }

    [Fact]
    public void ConsolidatePositions_RemovesAssetWhenFullySold()
    {
        var txs = new List<PortfolioTransaction>
        {
            new("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "WEGE3", "Ações BR", 10, 50.0, 500.0, 0, "Confirmado", ""),
            new("tx2", "uid-1", "2026-02-10", "Negociação", "Venda", "WEGE3", "Ações BR", 10, 55.0, 550.0, 0, "Confirmado", "")
        };

        var assets = PortfolioConsolidationEngine.ConsolidatePositions("uid-1", txs);
        Assert.Empty(assets);
    }

    [Fact]
    public void DeduplicateTransactions_FiltersExactDuplicatesDeterministically()
    {
        var existing = new[]
        {
            new PortfolioTransaction("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "PETR4", "Ações BR", 10, 38.0, 380.0, 0, "Confirmado", "")
        };
        var incoming = new[]
        {
            new PortfolioTransaction("tx-dup", "uid-1", "2026-01-10", "Negociação", "Compra", "petr4", "Ações BR", 10, 38.0, 380.0, 0, "Confirmado", "dup"),
            new PortfolioTransaction("tx-new", "uid-1", "2026-01-11", "Negociação", "Compra", "PETR4", "Ações BR", 5, 39.0, 195.0, 0, "Confirmado", "new")
        };

        var (newItems, skipped) = PortfolioConsolidationEngine.DeduplicateTransactions(existing, incoming);

        Assert.Equal(1, skipped);
        var added = Assert.Single(newItems);
        Assert.Equal("tx-new", added.Id);
    }
}
