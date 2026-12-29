using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public class LiquidityNoticeTests
{
    static readonly DateOnly Today = new(2026, 11, 30);

    sealed class Clock : TimeProvider
    {
        // Still the 30th in São Paulo.
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
    }

    static PortfolioAsset Asset(string? maturity = null, string cls = "Renda Fixa", string? product = "p", string ticker = "DEB-X") =>
        new("a", "u", ticker, ticker, cls, "", "BRL", 1, 1000, 1000, 1, 1000, 1000, CustomProductId: product,
            Pricing: new("curve", "2026-11-30", 1000, 1000, null, 0, maturity, []));

    static LiquidityNotice[] Notices(string? liquidity, string? maturity, PortfolioAsset? asset = null) =>
        [.. LiquidityNotice.Build(new("u", [asset ?? Asset()], [], [new("p", "u", "DEB-X", "X", "Debênture", "E", "prefixado", 12,
            Maturity: maturity, Liquidity: liquidity)], [], [], new(), ""), Today)];

    [Fact]
    public void APositionIsFlaggedUntilTheDayItsContractLetsItOut()
    {
        Assert.Equal(new LiquidityNotice("DEB-X", "p", "maturity", "2030-01-15"), Assert.Single(Notices("vencimento", "2030-01-15")));
        Assert.Equal(new LiquidityNotice("DEB-X", "p", "grace_period", "2026-12-01"), Assert.Single(Notices("2026-12-01", "2030-01-15")));
        // The holder's own maturity wins, for a paper locked until it.
        Assert.Equal("2031-06-30", Assert.Single(Notices("vencimento", "2030-01-15", Asset("2031-06-30"))).RedeemableFrom);

        // On the day itself it is free.
        Assert.Empty(Notices("2026-11-30", null));
        Assert.Empty(Notices("vencimento", "2026-11-30"));
        // Daily, silent, or a contract that is not this position's.
        Assert.Empty(Notices("diaria", "2030-01-15"));
        Assert.Empty(Notices(null, "2030-01-15"));
        Assert.Empty(Notices("vencimento", "2030-01-15", Asset(product: null)));
        Assert.Empty(Notices("vencimento", "2030-01-15", Asset(ticker: "OUTRO")));
        Assert.Empty(Notices("vencimento", "2030-01-15", Asset(cls: "Previdência / Outros")));
    }

    [Fact]
    public async Task TheReadCarriesTheNoticeAndNothingElseChanges()
    {
        async Task<PortfolioSnapshot> Read(string liquidity)
        {
            var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
            repo.Assets.Add(Asset());
            repo.Products.Add(new("p", "u", "DEB-X", "X", "Debênture", "E", "prefixado", 12, Liquidity: liquidity));
            return await new GetPortfolioUseCase(repo, clock: new Clock()).ExecuteAsync("u", default);
        }
        var locked = await Read("2026-12-01");
        Assert.Equal("2026-12-01", Assert.Single(locked.LiquidityNotices!).RedeemableFrom);
        var free = await Read("2026-11-30");
        Assert.Null(free.LiquidityNotices);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(free.Assets), System.Text.Json.JsonSerializer.Serialize(locked.Assets));
        Assert.DoesNotContain("liquidityNotices", System.Text.Json.JsonSerializer.Serialize(free, System.Text.Json.JsonSerializerOptions.Web));
        Assert.Equal(locked.LiquidityNotices, CompreiNoTopo.Api.Contracts.PortfolioReadResponse.From(locked, null).LiquidityNotices);
    }
}
