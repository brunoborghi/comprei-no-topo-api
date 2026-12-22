using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class CorporateDividendCanonicalizerTests
{
    [Fact]
    public void Hgru11_B3AndCvmShiftedExDate_KeepsSingleJuneCompetenceFromB3()
    {
        var events = new List<HistoricalDividendEvent>
        {
            new(new DateOnly(2026, 5, 29), 0.95, "BRL", PaymentDate: new DateOnly(2026, 6, 15), Source: "b3", Label: "Rendimento"),
            new(new DateOnly(2026, 6, 30), 0.95, "BRL", PaymentDate: new DateOnly(2026, 6, 15), Source: "cvm", Label: "Rendimento FII (CVM)")
        };

        var canonical = CorporateDividendCanonicalizer.Canonicalize(events, assetClass: "FIIs", ticker: "HGRU11");

        var kept = Assert.Single(canonical);
        Assert.Equal("b3", kept.Source);
        Assert.Equal(0.95, kept.AmountPerShare);
        Assert.Equal(new DateOnly(2026, 6, 15), kept.PaymentDate);
    }

    [Fact]
    public void Petr4_B3AndYahooRoundedAmount_KeepsB3Value()
    {
        var events = new List<HistoricalDividendEvent>
        {
            new(new DateOnly(2025, 12, 11), 1.244, "BRL", PaymentDate: new DateOnly(2026, 1, 7), Source: "yahoo", Label: "Dividendo"),
            new(new DateOnly(2025, 12, 12), 1.24, "BRL", PaymentDate: new DateOnly(2026, 1, 7), Source: "b3", Label: "Dividendo")
        };

        var canonical = CorporateDividendCanonicalizer.Canonicalize(events, assetClass: "Ações BR", ticker: "PETR4");

        var kept = Assert.Single(canonical);
        Assert.Equal("b3", kept.Source);
        Assert.Equal(1.24, kept.AmountPerShare);
    }

    [Fact]
    public void B3sa3_TwoDistinctJcpLegsOnSameDay_ArePreserved()
    {
        var events = new List<HistoricalDividendEvent>
        {
            new(new DateOnly(2025, 12, 30), 0.08, "BRL", IsJcp: true, PaymentDate: new DateOnly(2026, 1, 12), Source: "b3", Label: "JCP"),
            new(new DateOnly(2025, 12, 30), 0.07, "BRL", IsJcp: true, PaymentDate: new DateOnly(2026, 1, 12), Source: "b3", Label: "JCP")
        };

        var canonical = CorporateDividendCanonicalizer.Canonicalize(events, assetClass: "Ações BR", ticker: "B3SA3");

        Assert.Equal(2, canonical.Count);
        Assert.Contains(canonical, e => Math.Abs(e.AmountPerShare - 0.08) < 0.0001);
        Assert.Contains(canonical, e => Math.Abs(e.AmountPerShare - 0.07) < 0.0001);
    }

    [Fact]
    public void Petr4_EqualJcpInstallmentsWithDistinctPaymentDates_ArePreserved()
    {
        var events = new List<HistoricalDividendEvent>
        {
            new(new DateOnly(2026, 4, 22), 0.3131, "BRL", IsJcp: true, PaymentDate: new DateOnly(2026, 5, 20), Source: "b3", Label: "JCP"),
            new(new DateOnly(2026, 4, 22), 0.3131, "BRL", IsJcp: true, PaymentDate: new DateOnly(2026, 6, 22), Source: "b3", Label: "JCP"),
            new(new DateOnly(2026, 4, 23), 0.3131, "BRL", IsJcp: true, PaymentDate: null, Source: "yahoo", Label: "Provento")
        };

        var canonical = CorporateDividendCanonicalizer.Canonicalize(events, assetClass: "Ações BR", ticker: "PETR4");

        Assert.Equal(2, canonical.Count);
        Assert.All(canonical, e => Assert.Equal("b3", e.Source));
        Assert.Contains(canonical, e => e.PaymentDate == new DateOnly(2026, 5, 20));
        Assert.Contains(canonical, e => e.PaymentDate == new DateOnly(2026, 6, 22));
    }

    [Fact]
    public void Petr4_YahooDividendLabel_CollapsesIntoB3Jcp()
    {
        var events = new List<HistoricalDividendEvent>
        {
            new(new DateOnly(2026, 8, 21), 0.6741, "BRL", IsJcp: true, PaymentDate: new DateOnly(2026, 11, 23), Source: "b3", Label: "JCP"),
            new(new DateOnly(2026, 8, 22), 0.6741, "BRL", IsJcp: false, PaymentDate: null, Source: "yahoo", Label: "Provento")
        };

        var canonical = CorporateDividendCanonicalizer.Canonicalize(events, assetClass: "Ações BR", ticker: "PETR4");

        var kept = Assert.Single(canonical);
        Assert.Equal("b3", kept.Source);
        Assert.True(kept.IsJcp);
        Assert.Equal(new DateOnly(2026, 11, 23), kept.PaymentDate);
    }
}
