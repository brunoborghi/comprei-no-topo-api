using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public class InstrumentCertificationTests
{
    private static readonly DateOnly Record = new(2026, 2, 2);
    private static readonly DateOnly Pay = new(2026, 2, 5);
    private const string Isin = "BRABC1CTF000";
    private static readonly PortfolioTransaction Buy = new("1", "synthetic", "2026-02-02", "Negociação",
        "Compra", "ABC11", "FIIs", 10, 10, 100, 0, "Confirmado", "");
    private static readonly InstrumentRelease Release = new("synthetic", Pay,
        [new("ABC11", Record, [["issuer", Isin]])], [], [],
        [new("a", new string('a', 64), "ABC11", Isin, "issuer", "Rendimento", Record, Pay, 2m)], []);

    [Fact]
    public void IdentityRequiresIssuerAndUniqueIsinOnRecordDate()
    {
        Assert.Empty(Release.Project([Buy], Pay.AddDays(-1)));
        Assert.Equal(20m, Assert.Single(Release.Project([Buy], Pay)).EstimatedGross);
        foreach (InstrumentObservation observation in new InstrumentObservation[] {
            new("ABC11", Record.AddDays(-1), [["issuer", Isin]]),
            new("ABC11", Record, [["issuer", Isin], ["other", Isin]]),
            new("ABC11", Record, [["other", Isin]]),
            new("ABC11", Record, [["issuer", "BRABC2CTF000"]]) })
        {
            var invalid = Release with { Observations = [observation] };
            var row = Assert.Single(invalid.Project([Buy], Pay));
            Assert.Equal("identity_review", row.Status);
            Assert.Null(row.EstimatedGross);
        }
    }

    [Fact]
    public void ForeignExDateAndPtaxNeverRepriceDomesticIncome()
    {
        var release = Release with { Foreign = [new("USD1", Record, Pay, 2m, ["synthetic"])] };
        var trade = Buy with { Id = "2", Currency = "USD", Ticker = "USD1" };
        Assert.Single(release.Project([Buy, trade], Pay));
        var rows = release.Project([Buy, trade with { Date = "2026-01-30" }], Pay);
        var missing = IncomeContribution.Calculate(rows, null, new Dictionary<DateOnly, double> { [Pay.AddDays(1)] = 6 });
        Assert.Equal("missing_fx", missing.Single(x => x.Ticker == "USD1").BasisGap);
        var exact = IncomeContribution.Calculate(rows, null, new Dictionary<DateOnly, double> { [Pay] = 5 });
        var domestic = exact.Single(x => x.Ticker == "ABC11");
        Assert.Equal(20m, domestic.GrossBrl);
        Assert.Null(domestic.FxRate);
        Assert.Equal(100m, exact.Single(x => x.Ticker == "USD1").GrossBrl);
        Assert.All(exact, x => Assert.Null(x.PercentagePoints));
    }
}
