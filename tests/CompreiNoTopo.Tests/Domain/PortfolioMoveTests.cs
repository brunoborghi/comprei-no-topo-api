using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class PortfolioMoveTests
{
    private static readonly DateOnly Today = new(2026, 12, 30), Yesterday = new(2026, 12, 29);

    private static PortfolioAsset Asset(string ticker, double quantity, double balance, string assetClass = "Ações BR", string currency = "BRL") =>
        new(ticker, "synthetic", ticker, ticker, assetClass, "", currency, quantity, 1, 1, 1, balance, balance);

    private static PortfolioTransaction Trade(string ticker, string type, double quantity, double total, double fees = 0, string group = "Negociação",
        string assetClass = "Ações BR", double? factor = null) =>
        new(Guid.NewGuid().ToString(), "synthetic", "2026-12-30", group, type, ticker, assetClass, quantity, null, total, fees, "Confirmado", "", EventFactor: factor);

    private static MarketPrice Price(double price, double? before, string currency = "BRL", DateOnly? traded = null, DateOnly? collected = null) =>
        new(price, before, currency, traded ?? Today, collected ?? Today);

    private static PortfolioMove? Move(PortfolioAsset[] assets, Dictionary<string, MarketPrice> prices, MarketPrice? dollar = null, params PortfolioTransaction[] trades) =>
        PortfolioMove.On(Today, assets, trades, prices, dollar);

    [Fact]
    public void EachPositionCountsFromTheCloseBeforeAndNotFromTheStoredBalance()
    {
        // The stored balance is days old. It must not enter the move of a listed position.
        var move = Move([Asset("AAAA3", 100, 700), Asset("BBBB4", 50, 1)], new() { ["AAAA3"] = Price(11, 10), ["BBBB4"] = Price(19, 20) })!;
        Assert.Equal(50, move.Brl);
        Assert.Equal(2.5, move.Pct, 9);
        Assert.Equal(2050, move.BalanceBrl);
        Assert.False(move.Partial);
        Assert.Equal([("AAAA3", 10d), ("BBBB4", -5d)], move.Assets.Select(a => (a.Ticker, Math.Round(a.Pct, 6))));
    }

    [Fact]
    public void FixedIncomeWeighsWithoutMovingAndIsNotAGap()
    {
        var move = Move([Asset("AAAA3", 100, 1000), Asset("CDB", 1, 1000, "Renda Fixa"), Asset("TESOURO", 1, 500, "Tesouro")],
            new() { ["AAAA3"] = Price(11, 10) })!;
        Assert.Equal((100m, 4d, false), (move.Brl, Math.Round(move.Pct, 9), move.Partial));
    }

    [Fact]
    public void ABuyOfTheDayIsNotAGainAndItsOwnMoveCountsFromThePricePaid()
    {
        // 100 held from 10 to 11 is 100. The other 100, bought at 10.50 with 2 of fees, gain 48.
        var move = Move([Asset("AAAA3", 200, 2200)], new() { ["AAAA3"] = Price(11, 10) }, null, Trade("AAAA3", "Compra", 100, 1050, 2))!;
        Assert.Equal(148, move.Brl);
        Assert.Equal(148d / 2052 * 100, move.Pct, 9);
    }

    [Fact]
    public void ASaleOfTheDayCountsUpToThePriceSoldEvenWhenNothingIsLeft()
    {
        var move = Move([Asset("AAAA3", 100, 1100)], new() { ["AAAA3"] = Price(11, 10), ["CCCC3"] = Price(30, 20) }, null, Trade("CCCC3", "Venda", 10, 250))!;
        // Sold at 25 from a close of 20. What it did afterwards does not matter.
        Assert.Equal(150, move.Brl);
        Assert.Equal(1100, move.BalanceBrl);
        Assert.Equal(["AAAA3", "CCCC3"], PortfolioMove.Tickers([Asset("AAAA3", 1, 1), Asset("CDB", 1, 1, "Renda Fixa")], [Trade("CCCC3", "Venda", 10, 250)], Today));
    }

    [Fact]
    public void ADollarPositionMovesWithThePriceAndWithTheExchangeRate()
    {
        var assets = new[] { Asset("AAPL", 10, 1, "Stocks EUA", "USD") };
        var prices = new Dictionary<string, MarketPrice> { ["AAPL"] = Price(110, 100, "USD") };
        var move = Move(assets, prices, Price(5.5, 5))!;
        Assert.Equal((1050m, 21d), (move.Brl, Math.Round(move.Pct, 9)));
        // The move of the asset is in its own currency.
        Assert.Equal(10, move.Assets[0].Pct, 9);
        // Without the exchange rate there is nothing to say about it.
        Assert.Null(Move(assets, prices));
    }

    [Fact]
    public void ATokenHeldInReaisIsPricedInDollars()
    {
        var move = Move([Asset("BTC", 1, 500, "Cripto")], new() { ["BTC"] = Price(110, 100, "USD") }, Price(5, 5))!;
        Assert.Equal((50m, 550m), (move.Brl, move.BalanceBrl));
    }

    [Fact]
    public void AMissingPriceIsAGapAndAStockThatDidNotTradeIsNot()
    {
        PortfolioAsset[] assets = [Asset("AAAA3", 100, 1000), Asset("DDDD11", 10, 1000, "FIIs")];
        var prices = new Dictionary<string, MarketPrice> { ["AAAA3"] = Price(11, 10) };
        var missing = Move(assets, prices)!;
        Assert.Equal((100m, true, 2100m), (missing.Brl, missing.Partial, missing.BalanceBrl));

        prices["DDDD11"] = Price(100, 98, traded: Yesterday);
        var quiet = Move(assets, prices)!;
        Assert.Equal((100m, 5d, false), (quiet.Brl, Math.Round(quiet.Pct, 9), quiet.Partial));

        // The source itself is from the day before: nobody knows whether it traded.
        prices["DDDD11"] = Price(100, 98, traded: Yesterday, collected: Yesterday);
        Assert.True(Move(assets, prices)!.Partial);
        prices["DDDD11"] = Price(100, null);
        Assert.True(Move(assets, prices)!.Partial);
    }

    [Fact]
    public void WithoutAnyPriceOfTheDayThereIsNoMove()
    {
        Assert.Null(Move([Asset("AAAA3", 100, 1000)], []));
        Assert.Null(Move([Asset("AAAA3", 100, 1000)], new() { ["AAAA3"] = Price(10, 9, traded: Yesterday) }));
        Assert.Null(Move([Asset("CDB", 1, 1000, "Renda Fixa")], []));
        Assert.Null(Move([], []));
    }

    [Fact]
    public void ASplitOrAConversionOfTheDayIsNotReadAsAMove()
    {
        PortfolioAsset[] assets = [Asset("AAAA3", 100, 1000), Asset("EEEE3", 200, 1000)];
        var prices = new Dictionary<string, MarketPrice> { ["AAAA3"] = Price(11, 10), ["EEEE3"] = Price(5, 10) };
        var split = Move(assets, prices, null, Trade("EEEE3", "Desdobramento", 0, 0, factor: 2))!;
        Assert.Equal((100m, true), (split.Brl, split.Partial));
        var conversion = Move(assets, prices, null, Trade("EEEE3", "Compra", 200, 1000, group: "Conversão"))!;
        Assert.Equal((100m, true), (conversion.Brl, conversion.Partial));
    }

    private static WealthDay Close(int day, decimal balance, decimal flow = 0) => new(new(2026, 12, day), balance, flow, false, false);

    [Fact]
    public void TheWeekChainsTheDaysAndLeavesOutTheMoneyThatCameIn()
    {
        var week = PeriodMove.Since(new(2026, 12, 25), [Close(24, 900), Close(25, 1000), Close(28, 1100), Close(29, 1650, 550)], 0, 1650, 1815)!;
        // +10%, then nothing on the day of the contribution, then +10% since the book was published.
        Assert.Equal((265m, 21d), (week.Brl, Math.Round(week.Pct, 9)));
    }

    [Fact]
    public void TheChangeOfPriceBasisOnTheLastDayIsNotAGain()
    {
        var week = PeriodMove.Since(new(2026, 12, 28), [Close(28, 1000), Close(29, 1130)], 30, 1130, 1130)!;
        Assert.Equal((100m, 10d), (week.Brl, Math.Round(week.Pct, 9)));
    }

    [Fact]
    public void AWeekWithoutItsFirstCloseIsNotAnswered()
    {
        Assert.Null(PeriodMove.Since(new(2026, 12, 28), [Close(24, 1000), Close(29, 1100)], 0, 1100, 1100));
        Assert.Null(PeriodMove.Since(new(2026, 12, 28), [], 0, 1100, 1100));
        Assert.Equal(0m, PeriodMove.Since(new(2026, 12, 28), [Close(28, 1000)], 0, 1000, 1000)!.Brl);
    }
}
