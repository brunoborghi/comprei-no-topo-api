using CompreiNoTopo.Infrastructure.Market;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class MarketProxyEventsFilterTests
{
    [Theory]
    [InlineData("RDB-NU-CLT", true)]
    [InlineData("RDB-NU-TURBOUV", true)]
    [InlineData("TESOURO-IPCA45", true)]
    [InlineData("PREV-IFM-B3", true)]
    [InlineData("TD-SELIC-2029", true)]
    [InlineData("ITUB4", false)]
    [InlineData("HGLG11", false)]
    [InlineData("NVDA", false)]
    public void IsNonExchangeTicker_FiltersFixedIncomeTreasuryAndPrevidencia(string ticker, bool expected)
    {
        Assert.Equal(expected, MarketProxyService.IsNonExchangeTicker(ticker));
    }
}
