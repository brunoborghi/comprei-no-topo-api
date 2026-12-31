using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;
using static CompreiNoTopo.Application.UseCases.Market.MarketSource;

namespace CompreiNoTopo.Tests.Application;

public sealed class MarketSourcePolicyTests
{
    public static TheoryData<MarketData, MarketSource[], MarketSource[]> B3 => new()
    {
        { MarketData.Quote, [Brapi, Yahoo, Stored], [Yahoo, Brapi, Stored] },
        { MarketData.Candles, [Brapi, Yahoo, Stored], [Yahoo, Brapi, Stored] },
        { MarketData.Dividends, [Brapi, MarketSource.B3, Yahoo, Cvm], [MarketSource.B3, Brapi, Yahoo, Cvm] },
        { MarketData.QuantityEvents, [Brapi, Yahoo], [Yahoo, Brapi] },
        { MarketData.MonthlyClose, [Cotahist, Brapi], [Cotahist, Yahoo] }
    };

    [Theory]
    [MemberData(nameof(B3))]
    public void TheSettingChoosesTheOrderOfB3(MarketData data, MarketSource[] brapi, MarketSource[] yahoo)
    {
        MarketSource[] Order(string? setting) => [.. new MarketSourcePolicy(() => setting).Order(MarketOrigin.B3, data)];
        Assert.Equal(brapi, Order("brapi"));
        Assert.Equal(brapi, Order(" BRAPI "));
        Assert.Equal(yahoo, Order("yahoo"));
        // Prices, candles, dividends and quantity events have moved. Nothing else moves before its delivery, and a typing mistake does not move it either.
        var unsetOrder = data is MarketData.MonthlyClose ? yahoo : brapi;
        foreach (var unset in new[] { null, "", "brappi" }) Assert.Equal(unsetOrder, Order(unset));
        Assert.Equal(unsetOrder, new MarketSourcePolicy().Order(MarketOrigin.B3, data));
        Assert.Equal([Yahoo], new MarketSourcePolicy(() => "brapi").Order(MarketOrigin.Other, data));
    }

    [Theory]
    [InlineData("PETR4", "PETR4", "PETR4.SA")]
    [InlineData(" petr4.sa ", "PETR4", "PETR4.SA")]
    [InlineData("^BVSP", "^BVSP", "^BVSP")]
    [InlineData("IFIX", "IFIX", "IFIX.SA")]
    [InlineData("^IFIX", "IFIX", "IFIX.SA")]
    [InlineData("IFIX.SA", "IFIX", "IFIX.SA")]
    [InlineData("", "", "")]
    [InlineData(null, "", "")]
    public void EachSourceHasItsNameForTheSameSymbol(string? given, string brapi, string yahoo)
    {
        Assert.Equal(brapi, BrapiSymbols.Canonical(given));
        Assert.Equal(brapi, BrapiSymbols.ToBrapi(given));
        Assert.Equal(yahoo, BrapiSymbols.ToYahoo(given));
    }

    private sealed class Series(string resolved, string currency) : OfflineQuoteProvider
    {
        public override Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct) =>
            Task.FromResult<CandleResponsePayload?>(new(symbol, resolved, "", "B3", currency, null, null, null, null, null, range, interval, false,
                [new(new DateTimeOffset(2026, 1, 7, 13, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), 1, 1, 1, 42, 1)], ""));
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 9, 1, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData("PETR4", "BRL", "PETR4", true)]
    [InlineData("PETR4", "BRL", "PETR4.SA", true)]
    [InlineData("PETR4", "BRL", "PETR3", false)]
    [InlineData("PETR4", "BRL", "PETR3.SA", false)]
    [InlineData("PETR4", "BRL", "", false)]
    [InlineData("AAPL", "USD", "AAPL", true)]
    [InlineData("AAPL", "USD", "AAPL.SA", false)]
    public async Task ADailySeriesIsAcceptedFromAnySourceButOnlyOfTheSameAsset(string ticker, string currency, string resolved, bool accepted)
    {
        var row = new PortfolioTransaction("1", "a", "2026-01-01", "Negociação", "Compra", ticker,
            currency == "BRL" ? "Ações BR" : "Stocks EUA", 1, 10, 10, 0, "Confirmado", "") with
        { Currency = currency };
        var context = new ConsolidationMarketContext(
            DailyBrlPrices: new Dictionary<(string, DateOnly), decimal> { [(ticker, new(2026, 1, 5))] = 10 },
            DailyPtaxSales: new Dictionary<DateOnly, double> { [new(2026, 1, 7)] = 5 });
        var result = await TwrMarketRefresh.ExtendAsync(context, [row], new Series(resolved, currency), default, new Clock());
        Assert.Equal(accepted, result.DailyBrlPrices!.ContainsKey((ticker, new(2026, 1, 7))));
    }
}
