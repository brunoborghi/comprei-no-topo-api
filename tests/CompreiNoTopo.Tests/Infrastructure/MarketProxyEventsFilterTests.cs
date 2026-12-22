using CompreiNoTopo.Application.DTOs;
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

    [Fact]
    public void CanonicalizeServerEvents_StaleFiiCache_DropsDuplicateCompetence()
    {
        var stale = new List<ServerCorporateEvent>
        {
            new("hgru-b3", "HGRU11", "dividend", "2026-05-29", "2026-06-15", 0.95, null, null, null, "BRL", "b3", "Rendimento"),
            new("hgru-cvm", "HGRU11", "dividend", "2026-06-30", "2026-06-15", 0.95, null, null, null, "BRL", "cvm", "Rendimento FII (CVM)"),
            new("hgru-split", "HGRU11", "split", "2024-01-10", null, null, 11, 10, "1.1", "BRL", "b3", "Desdobramento")
        };

        var canonical = MarketProxyService.CanonicalizeServerEvents("HGRU11", stale);

        Assert.Equal(2, canonical.Count);
        Assert.Contains(canonical, e => e.Source == "b3" && e.Kind == "dividend");
        Assert.Contains(canonical, e => e.Kind == "split");
        Assert.DoesNotContain(canonical, e => e.Source == "cvm");
    }

    [Fact]
    public void CanonicalizeServerEvents_Petr4Installments_KeepDistinctPaymentDates()
    {
        var raw = new List<ServerCorporateEvent>
        {
            new("petr-may", "PETR4", "jcp", "2026-04-22", "2026-05-20", 0.3131, null, null, null, "BRL", "b3", "JCP"),
            new("petr-jun", "PETR4", "jcp", "2026-04-22", "2026-06-22", 0.3131, null, null, null, "BRL", "b3", "JCP"),
            new("petr-yahoo", "PETR4", "jcp", "2026-04-23", null, 0.3131, null, null, null, "BRL", "yahoo", "Provento")
        };

        var canonical = MarketProxyService.CanonicalizeServerEvents("PETR4", raw);

        Assert.Equal(2, canonical.Count);
        Assert.Contains(canonical, e => e.PaymentDate == "2026-05-20" && e.Source == "b3");
        Assert.Contains(canonical, e => e.PaymentDate == "2026-06-22" && e.Source == "b3");
    }
}
