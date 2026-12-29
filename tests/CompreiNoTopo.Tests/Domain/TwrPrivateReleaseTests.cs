using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class TwrPrivateReleaseTests : IDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory();
    public void Dispose() => dir.Delete(true);

    private static readonly PortfolioTransaction Row = new("doc", "A", "2024-01-01", "Negociação", "Compra", "RDB-X",
        "Renda Fixa", 100, 1, 100, 0, "Confirmado", "", YieldCurve: new("pct_cdi", 100), ExternalId: "inv10:1");

    private string Write(string day = "2024-01-02", bool duplicate = false, string symbol = "RDB-X",
        PortfolioTransaction[]? rows = null, object? conversions = null, Dictionary<string, string>? instrumentDigests = null,
        BankMark[]? bankMarks = null)
    {
        var p = new { id = "1", day, symbol, netBrl = 1 };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            owner = "A",
            from = "2024-01-01",
            through = "2024-01-02",
            transactionDigest = TwrPrivateRelease.Digest(rows ?? [Row]),
            conversions,
            instrumentDigests,
            bankMarks,
            balances = new[] { new { symbol = "RDB-X", day = "2024-01-02", balance = 105 } },
            payments = duplicate ? new[] { p, p } : new[] { p }
        }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        File.WriteAllBytes(Path.Combine(dir.FullName, hash + ".json"), bytes);
        return hash;
    }

    [Fact]
    public void AdjustedDividendChecksEntitlementAndBothAmounts()
    {
        var trade = Row with { Ticker = "BBSE3", AssetClass = "Ações BR", YieldCurve = null, Quantity = 100, Date = "2026-02-12" };
        var next = trade with { Date = "2026-02-13", ExternalId = "inv10:2" };
        PaymentDayCheck(255m, 4m, true);
        PaymentDayCheck(250m, 4m, false);
        PaymentDayCheck(255m, 6m, false);
        void PaymentDayCheck(decimal nominal, decimal adjustment, bool expected)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                owner = "A",
                from = "2026-01-01",
                through = "2026-03-03",
                transactionDigest = TwrPrivateRelease.Digest([trade, next]),
                instrumentDigests = new Dictionary<string, string> { { "BBSE3", TwrPrivateRelease.Digest([trade, next]) } },
                balances = new[] { new { symbol = "RDB-X", day = "2026-03-03", balance = 1 } },
                payments = new[]{new{id="a",day="2026-03-02",symbol="BBSE3",netBrl=nominal},
                    new{id="b",day="2026-03-02",symbol="BBSE3",netBrl=adjustment}}
            });
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            File.WriteAllBytes(Path.Combine(dir.FullName, hash + ".json"), bytes);
            var release = TestReleaseFiles.Personal(dir.FullName, hash);
            Assert.Equal(expected, Assert.Single(release.VerifiedHistory("A", [trade, next], [], [], [])!.Days).Dated);
        }
    }

    [Fact]
    public void HistoryRespectsScopeAndHoldsPrincipalAndChangesForReview()
    {
        var fund = Row with { Ticker = "FUND11", AssetClass = "FIIs", YieldCurve = null };
        var release = TestReleaseFiles.Personal(dir.FullName, Write(symbol: "FUND11", rows: [fund],
            instrumentDigests: new() { ["FUND11"] = TwrPrivateRelease.Digest([fund]) }));
        var day = new DateOnly(2024, 1, 2);
        var parcel = new IncomeEvidence("FUND11", null, "Amortizacao", day, day, 1, "BRL", 1, null, "principal_review", []);
        Assert.Null(release.VerifiedHistory("B", [fund], [], [], []));
        Assert.Null(release.VerifiedHistory("A", [fund with { Quantity = 3 }], [], [], []));
        var held = Assert.Single(release.VerifiedHistory("A", [fund], [], [parcel], [])!.Days);
        Assert.True(held.Blocked);
        Assert.False(held.Principal);
        Assert.Equal(1m, Assert.Single(held.Installments));
        var amortization = parcel with
        {
            Isin = "BRIRDMCTF004",
            Pay = new DateOnly(2025, 12, 9),
            Rate = 4.306051918m,
            Quantity = 10,
            Sources = ["1048878/1/0/2"]
        };
        Assert.Equal(43.06m, decimal.Round(LiquidationBreakdown.From(amortization)!.GrossCash, 2));
        var income = parcel with { Kind = "Rendimento", Status = "estimated", EstimatedGross = 1 };
        var item = Assert.Single(release.VerifiedHistory("A", [fund], [], [income], [])!.Days);
        Assert.Equal(1m, item.NetBrl);
        Assert.True(item.Dated);
        Assert.False(item.Blocked);
    }

    [Fact]
    public void OnlyMatchingStockHistoryAndOwnerReceiveThePrivateReference()
    {
        var stock = Row with { Ticker = "XYZ", AssetClass = "Stocks EUA", Currency = "USD", YieldCurve = null };
        var release = TestReleaseFiles.Personal(dir.FullName, Write(symbol: "XYZ", rows: [stock], instrumentDigests: new() { ["XYZ"] = TwrPrivateRelease.Digest([stock]) }));
        var day = new DateOnly(2024, 1, 2);
        var uncertain = new IncomeEvidence("XYZ", null, "distribution", day, day, 1, "USD",
            null, null, "position_review", []);
        var payment = Assert.Single(release.VerifiedHistory("A", [stock], [], [uncertain], [])!.Days);
        Assert.False(payment.Blocked);
        Assert.False(payment.Dated);
        Assert.True(Assert.Single(release.VerifiedHistory("A", [stock], [],
            [uncertain with { Status = "identity_review" }], [])!.Days).Blocked);
        Assert.Equal(1d, Assert.Single(release.VerifiedStocks("A", [stock])).NetTotalBrl);
        Assert.Empty(release.VerifiedStocks("B", [stock]));
        Assert.Empty(release.VerifiedStocks("A", [stock with { Quantity = 9 }]));
        Assert.Empty(release.VerifiedStocks("A", [stock with { OwnerId = "B" }]));
        Assert.Empty(TestReleaseFiles.Personal(dir.FullName, Write()).VerifiedStocks("A", [Row]));
    }

    [Fact]
    public void ReplacingOneBoxRetainsIndependentReferencesAndOnlyMatchesItsOwnStatement()
    {
        var day = new DateOnly(2024, 1, 2);
        var stock = Row with { Ticker = "ABC3", ExternalId = "inv10:2", AssetClass = "Ações BR", YieldCurve = null };
        var box = Row with { Ticker = "RDB-NU-FII", ExternalId = "nubank-rdb:RDB-NU-FII:1" };
        var mark = new BankMark("A", box.Ticker!, day, 104, 102, TwrPrivateRelease.Digest([box]));
        var release = TestReleaseFiles.Personal(dir.FullName, Write(symbol: "ABC3", rows: [Row, stock],
            instrumentDigests: new() { ["ABC3"] = TwrPrivateRelease.Digest([stock]), ["RDB-X"] = TwrPrivateRelease.Digest([Row]) },
            bankMarks: [mark]));
        var context = release.Apply([box, stock], new());
        Assert.Single(context.InvestorPayments!.Entries);
        Assert.Empty(context.InvestorRdbBalances!);
        Assert.Single(context.BankMarks!);
        Assert.Null(release.Apply([box with { TotalBrl = 90 }, stock], new()).BankMarks);
        Assert.Null(release.Apply([box with { OwnerId = "other" }, stock], new()).InvestorPayments);
        var later = box with { Id = "later", Date = "2024-01-03", ExternalId = "later" };
        Assert.Single(release.Apply([box, later, stock], new()).BankMarks!);
        var rates = new Dictionary<DateOnly, double> { { day, 0.05 }, { day.AddDays(1), 0.05 } };
        var value = FixedIncomeYieldEngine.ComputeDetailedAccrual([box], box.YieldCurve!, day,
            historicalDailyCdiPct: rates, bankMarks: context.BankMarks);
        Assert.Equal(104, value.GrossBalanceBrl);
        Assert.Equal(102, value.NetBalanceBrl);
        Assert.Equal(100, value.RemainingPrincipalBrl);
        var next = FixedIncomeYieldEngine.ComputeDetailedAccrual([box, later], box.YieldCurve!, day.AddDays(1),
            historicalDailyCdiPct: rates, bankMarks: context.BankMarks);
        Assert.Equal(204.05, next.GrossBalanceBrl);
    }

    [Fact]
    public void AStatementOfAnyBankMarksItsOwnPaper()
    {
        var day = new DateOnly(2024, 1, 2);
        var paper = Row with { Ticker = "CDB-BANCO-1", ExternalId = "banco:1" };
        BankMark Mark(string owner = "A", string? symbol = null) =>
            new(owner, symbol ?? paper.Ticker!, day, 104, 102, TwrPrivateRelease.Digest([paper]));
        var context = TestReleaseFiles.Personal(dir.FullName, Write(bankMarks: [Mark()])).Apply([paper], new());
        Assert.Equal("CDB-BANCO-1", Assert.Single(context.BankMarks!).Symbol);
        var value = FixedIncomeYieldEngine.ComputeDetailedAccrual([paper], paper.YieldCurve!, day,
            historicalDailyCdiPct: new Dictionary<DateOnly, double> { [day] = 0.05 }, bankMarks: context.BankMarks);
        Assert.Equal((104, 102), (value.GrossBalanceBrl, value.NetBalanceBrl));

        // A mark still needs a paper to name and the owner of the file.
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Personal(dir.FullName, Write(bankMarks: [Mark(symbol: " ")])));
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Personal(dir.FullName, Write(bankMarks: [Mark("B")])));
    }

    [Fact]
    public void InvalidTaxBreakdownCannotBePublishedOrTransferredToAnotherOwner()
    {
        var box = Row with { Ticker = "RDB-NU-X", ExternalId = "sale", Type = "Venda" };
        var statement = new FixedIncomeStatement([], [new("sale", 100, 90, 2, 3)]);
        var mark = new BankMark("A", box.Ticker!, new DateOnly(2024, 1, 2), 104, 102,
            TwrPrivateRelease.Digest([box]), statement);
        var release = TestReleaseFiles.Personal(dir.FullName, Write(bankMarks: [mark]));
        Assert.Null(release.Apply([box with { OwnerId = "B" }], new()).BankMarks);
        Assert.Throws<InvalidDataException>(() => release.Apply([box], new()));
    }

    private static readonly PortfolioTransaction Sale = Row with
    {
        Id = "sale",
        ExternalId = "inv10:2",
        Type = "Venda",
        Ticker = "OLD",
        AssetClass = "Ações",
        YieldCurve = null
    };
    private static readonly PortfolioTransaction Purchase = Sale with
    {
        Id = "purchase",
        ExternalId = "inv10:3",
        Type = "Compra",
        Ticker = "NEW"
    };
    private static object Pair(string sale = "inv10:2", string purchase = "inv10:3") =>
        new { saleExternalId = sale, purchaseExternalId = purchase, day = "2024-01-01", totalBrl = 100m };

    [Fact]
    public void ConversionProjectionIsOptionalBoundToDigestAndNeverMutatesLedger()
    {
        PortfolioTransaction[] rows = [Row, Sale, Purchase];
        var legacy = TestReleaseFiles.Personal(dir.FullName, Write(rows: rows));
        Assert.Null(legacy.Apply(rows, new()).InvestorConversions);
        var release = TestReleaseFiles.Personal(dir.FullName, Write(rows: rows, conversions: new[] { Pair() }));
        var context = release.Apply(rows, new());
        var projection = Assert.IsType<TwrConversionProjection>(context.InvestorConversions);
        Assert.Equal(new[] { Row, Sale with { Group = "Conversão" }, Purchase with { Group = "Conversão" } },
            projection.Project(rows));
        Assert.All(rows, r => Assert.Equal("Negociação", r.Group));
        Assert.Null(release.Apply([Row with { TotalBrl = 101 }, Sale, Purchase], context).InvestorConversions);
        Assert.Null(release.Apply([Row with { OwnerId = "other" }, Sale, Purchase], context).InvestorConversions);
        PortfolioTransaction[] subset = [Row, Purchase];
        Assert.Same(subset, projection.Project(subset));
    }

    [Fact]
    public void InvalidPairCannotChangeCashFlowsEvenWithMatchingDigest()
    {
        foreach (var invalid in new[]
        {
            Sale with { Type="Compra" }, Sale with { Ticker="new" }, Sale with { FeesBrl=1 },
            Sale with { Date="2024-01-02" }, Sale with { Quantity=0 }, Sale with { TotalBrl=99.98 },
            Sale with { Status="Cancelado" }, Sale with { ExternalId="inv10:4" }, Sale with { Currency="USD" }
        })
        {
            PortfolioTransaction[] rows = [Row, invalid, Purchase];
            var release = TestReleaseFiles.Personal(dir.FullName, Write(rows: rows, conversions: new[] { Pair() }));
            var context = release.Apply(rows, new());
            Assert.Null(context.InvestorConversions);
            Assert.NotNull(context.InvestorPayments);
        }
        foreach (var malformed in new[] { new[] { Pair(), Pair() }, new[] { Pair("inv10:3") }, new[] { Pair("unknown") } })
            Assert.Throws<InvalidDataException>(() =>
                TestReleaseFiles.Personal(dir.FullName, Write(conversions: malformed)));
    }

    [Fact]
    public void DigestPinsHistoricalEconomicsAndOwnerButAllowsFutureRows()
    {
        var release = TestReleaseFiles.Personal(dir.FullName, Write());
        var later = Row with { Id = "next", ExternalId = null, Date = "2024-01-03" };
        var accepted = release.Apply([later, Row with { Id = "reimported" }], new());
        Assert.Equal(105m, accepted.InvestorRdbBalances![("A", "RDB-X", new(2024, 1, 2))]);
        Assert.Equal(1, Assert.Single(accepted.InvestorPayments!.Entries).NetTotalBrl);
        foreach (PortfolioTransaction[] changed in new PortfolioTransaction[][]
        {
            [],[Row with {OwnerId="B"}],[Row, later with {OwnerId="B"}],
            [Row,Row],[Row with {TotalBrl=99}],[Row with {YieldCurve=new("pct_cdi",120)}],
            [Row with {Status="Cancelado"}],[Row with {ExternalId="other"}]
        })
        {
            var rejected = release.Apply(changed, accepted);
            Assert.Null(rejected.InvestorRdbBalances);
            Assert.Null(rejected.InvestorPayments);
        }
    }

    [Fact]
    public void UnrelatedInstrumentCannotReplaceOfficialPayments()
    {
        var release = TestReleaseFiles.Personal(dir.FullName, Write(symbol: "other"));
        var context = release.Apply([Row], new());
        Assert.Null(context.InvestorRdbBalances);
        Assert.Null(context.InvestorPayments);
    }

    [Fact]
    public void HostedManifestDrivesPrimaryButExpiresAtCutoff()
    {
        var release = TestReleaseFiles.Personal(dir.FullName, Write());
        var end = new DateOnly(2024, 1, 3);
        var context = release.Apply([Row], new(DailyBrlPrices: new Dictionary<(string, DateOnly), decimal>
        { [("A", end)] = 1 }, HistoricalDailyCdiPct: new Dictionary<DateOnly, double>
        { [end.AddDays(-1)] = 0, [end] = 0 }));
        var covered = new ConsolidatedDividendEntry("1", "2024-01-02", "", "RDB-X", "Renda Fixa", "Rendimento", 0, 0,
            "BRL", 1, 8, "official", "");
        var income = new DividendsConsolidatedSummary(10, 0, 0, 0, 0, [], [],
            [covered, covered with { Id = "2", Date = "2024-01-03", NetTotalBrl = 2 }]);
        var report = ObservedReturns.Build([Row], [], end, context, income);
        Assert.Equal("daily_twr", report.PrimaryManagement!.Method);
        Assert.Equal((1.06m * 107 / 105 - 1) * 100, report.PrimaryManagement.LinkedPct!.Value, 8);
        Assert.Equal(8m, report.PrimaryManagement.ComparisonPct);
        Assert.Equal(10, income.Entries.Sum(e => e.NetTotalBrl));
    }

    [Fact]
    public void RejectsInvalidManifestOrTampering()
    {
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Personal(dir.FullName, Write("2024-01-03")));
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Personal(dir.FullName, Write(duplicate: true)));
        var hash = Write();
        File.AppendAllText(Path.Combine(dir.FullName, hash + ".json"), " ");
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Personal(dir.FullName, hash));
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Personal(dir.FullName, "../invalid"));
    }
}
