using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class CorporateDividendCanonicalizerTests
{
    private static HistoricalDividendEvent Feed(double unit, int day = 13) =>
        new(new DateOnly(2026, 2, day), unit, "BRL", Source: "yahoo", EventId: $"feed-{day}");

    private static HistoricalDividendEvent Paid(double unit, string part, int pay, bool jcp = false) =>
        new(new DateOnly(2026, 2, 12), unit, "BRL", jcp, new DateOnly(2026, 3, pay), "b3", EventId: "official",
            Installment: part, RecordDate: new DateOnly(2026, 2, 12));

    [Fact]
    public void FeedTotalSettledByAnotherSourceIsNotASecondDistribution()
    {
        // One total on the next trading day against three installments of the official source.
        var kept = CorporateDividendCanonicalizer.WithoutSettled(
            [Paid(0.45, "1", 2, jcp: true), Paid(0.4, "2", 20), Paid(0.15, "3", 20, jcp: true), Feed(1)]);
        Assert.Equal(3, kept.Count);
        Assert.DoesNotContain(kept, e => e.Source == "yahoo");

        // The feed adjusts its unit for later quantity events: a larger official unit is the same money.
        Assert.Single(CorporateDividendCanonicalizer.WithoutSettled([Paid(1.2, "1", 2), Feed(1)]));

        // An installment the official source does not have yet stays, for what is missing.
        var partial = CorporateDividendCanonicalizer.WithoutSettled([Paid(0.6, "1", 2), Feed(1)]);
        Assert.Equal(0.4, Assert.Single(partial, e => e.Source == "yahoo").AmountPerShare, 10);
    }

    [Fact]
    public void FeedTotalStaysWhenNoOtherSourceSettledIt()
    {
        // Nothing official.
        Assert.Single(CorporateDividendCanonicalizer.WithoutSettled([Feed(1)]));
        // Far in time.
        Assert.Equal(2, CorporateDividendCanonicalizer.WithoutSettled([Paid(1, "1", 2), Feed(1, 20)]).Count);
        // Another currency.
        Assert.Equal(2, CorporateDividendCanonicalizer.WithoutSettled([Paid(1, "1", 2) with { Currency = "USD" }, Feed(1)]).Count);
        // The same source: an official installment that has no payment date yet.
        Assert.Equal(2, CorporateDividendCanonicalizer.WithoutSettled([Paid(1, "1", 2), Paid(1, "2", 2) with { PaymentDate = null }]).Count);
        // Each installment settles one total.
        var two = CorporateDividendCanonicalizer.WithoutSettled([Paid(1, "1", 2), Feed(1, 11), Feed(1)]);
        Assert.Single(two, e => e.Source == "yahoo");
    }

    private static HistoricalDividendEvent[] Pair(int month, double total, double paid) =>
    [
        new(new DateOnly(2025, month, 13), total, "BRL", Source: "yahoo", EventId: $"feed-{month}"),
        new(new DateOnly(2025, month, 12), paid, "BRL", false, new DateOnly(2025, month, 28), "brapi", EventId: $"paid-{month}")
    ];

    [Fact]
    public void FeedTotalOnAnotherUnitBaseLeavesNoRemainder()
    {
        // The settled source pays the same share of every total: the two count the unit differently
        // (a split, a bonus, a change of class). Nothing is missing.
        var rebased = CorporateDividendCanonicalizer.WithoutSettled(
            [.. Pair(3, 0.8697, 0.6261), .. Pair(6, 1.1344, 0.8166), .. Pair(9, 0.3040, 0.2189)]);
        Assert.Equal(3, rebased.Count);
        Assert.DoesNotContain(rebased, e => e.Source == "yahoo");

        // The share changes when the unit does: each stretch still repeats.
        var twoBases = CorporateDividendCanonicalizer.WithoutSettled(
            [.. Pair(2, 1, 0.5), .. Pair(4, 0.8, 0.4), .. Pair(8, 1, 0.75), .. Pair(10, 0.4, 0.3)]);
        Assert.DoesNotContain(twoBases, e => e.Source == "yahoo");

        // Shares that do not repeat are installments still to come.
        var missing = CorporateDividendCanonicalizer.WithoutSettled(
            [.. Pair(3, 1, 0.6), .. Pair(6, 1, 1), .. Pair(9, 1, 0.45)]);
        Assert.Equal([0.4, 0.55], missing.Where(e => e.Source == "yahoo").Select(e => Math.Round(e.AmountPerShare, 10)));
    }

    private static HistoricalDividendEvent Twin(int? payMonth, string part = "1") =>
        new(new DateOnly(2026, 2, 12), 0.5, "BRL", false, payMonth is { } m ? new DateOnly(2026, m, 10) : null, "brapi",
            EventId: "twin", Installment: part);

    [Fact]
    public void SameIdentityWithTwoPaymentDatesIsTwoInstallmentsAndStaysSo()
    {
        var once = CorporateDividendCanonicalizer.Canonicalize([Twin(5), Twin(3), Twin(4), Twin(3)], ticker: "TEST3");
        Assert.Equal([Twin(3), Twin(4, "2"), Twin(5, "3")], once);

        Assert.Equal(once, CorporateDividendCanonicalizer.Canonicalize(once, ticker: "TEST3"));
        Assert.Equal(once, CorporateDividendCanonicalizer.Canonicalize(once.AsEnumerable().Reverse().ToList(), ticker: "TEST3"));
    }

    [Fact]
    public void NewInstallmentNumbersSkipTheOnesTheSourceAlreadyUses()
    {
        var once = CorporateDividendCanonicalizer.Canonicalize(
            [Twin(3), Twin(4), Twin(5, "2"), Twin(6, "4") with { IsJcp = true }, Twin(7)], ticker: "TEST3");
        Assert.Equal(["1", "3", "2", "4", "5"], once.Select(e => e.Installment));
        Assert.Equal(once, CorporateDividendCanonicalizer.Canonicalize(once, ticker: "TEST3"));
    }

    [Fact]
    public void UndatedCopyGivesWayToTheDatedOne()
    {
        Assert.Equal([Twin(3)], CorporateDividendCanonicalizer.Canonicalize([Twin(null), Twin(3)], ticker: "TEST3"));
        Assert.Equal([Twin(3), Twin(4, "2")],
            CorporateDividendCanonicalizer.Canonicalize([Twin(null), Twin(3), Twin(4)], ticker: "TEST3"));
        Assert.Equal([Twin(null)], CorporateDividendCanonicalizer.Canonicalize([Twin(null), Twin(null)], ticker: "TEST3"));
    }

    [Fact]
    public void ARevisedPaymentDateIsNotAnotherInstallment()
    {
        var revised = Twin(4) with { Revision = 2 };
        Assert.Equal([revised], CorporateDividendCanonicalizer.Canonicalize([Twin(3), revised], ticker: "TEST3"));
    }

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
