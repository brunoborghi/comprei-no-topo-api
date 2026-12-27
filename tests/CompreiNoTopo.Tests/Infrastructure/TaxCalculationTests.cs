using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class TaxCalculationTests
{
    static readonly DateOnly Today = new(2026, 12, 25);
    static PortfolioTransaction T(string day, string symbol, string type, int units, double gross, double fee = 0, string product = "FIIs") =>
        new(Guid.NewGuid().ToString(), "u", day, "Negociação", type, symbol, product, units, null, gross, fee, "Confirmado", "");
    static PortfolioSnapshot Data(params PortfolioTransaction[] ts) =>
        new("u", [], [.. ts], [], [], [], new(), "", Coverage: new(1, 1, ts.Length, 0, 0, true, "current"));
    static TaxReport Report(PortfolioSnapshot data, int year = 2026, TaxInputs? settings = null)
    {
        settings?.Validate(data, Today);
        return TaxReport.Build(data, "u", year, Today, settings);
    }
    static TaxBalance Row(TaxReport report, int month, string mode = "fii") =>
        report.Assessment!.Periods[month - 1].Balances.Single(b => b.Mode == mode);

    [Fact]
    public void ConversionsDoNotInflateSalesOrReuseOldBasis()
    {
        var data = Data(T("2024-01-01", "MALL11", "Compra", 10, 800, 2),
            T("2025-07-22", "MALL11", "Venda", 10, 900), T("2025-07-22", "PMLL11", "Compra", 10, 900),
            T("2026-02-04", "PMLL11", "Venda", 5, 500, 3),
            T("2024-01-01", "IRDM11", "Compra", 100, 9000),
            T("2025-12-02", "IRDM11", "Venda", 100, 9000), T("2025-12-02", "IRIM15", "Compra", 88, 9000),
            T("2025-12-10", "IRIM15", "Venda", 88, 9000), T("2025-12-10", "IRIM11", "Compra", 88, 9000),
            T("2026-01-05", "IRIM11", "Venda", 88, 7000));
        var previous = Report(data, 2025);
        Assert.Null(previous.AnnualSalesBrl);
        Assert.Equal(3, previous.Sections.Single(s => s.Title == "Eventos").Rows.Count);
        var current = Report(data);
        Assert.Equal(7338.73m, Row(current, 1).Cost);
        Assert.Equal(96m, Row(current, 2).Result);
        Assert.Equal(242.73m, Row(current, 2).Remaining);
        Assert.Equal(0m, Row(current, 2).Estimate);
        Assert.Equal(7500m, current.AnnualSalesBrl);
        Assert.Equal(10, data.Transactions.Count);
    }
    [Fact]
    public void SameDateAloneIsNotAConversion()
    {
        var data = Data(T("2025-07-22", "MALL11", "Venda", 2, 200), T("2025-07-22", "PMLL11", "Compra", 1, 200));
        var r = Report(data, 2025);
        Assert.Equal(200m, r.AnnualSalesBrl);
        Assert.Null(Row(r, 7).Result);
        Assert.Null(Row(Report(data), 1).Estimate);
    }
    [Fact]
    public void SplitsBonusReverseAndAmortizationPreserveWeightedCost()
    {
        var r = Report(Data(T("2024-01-01", "ZZZZ11", "Compra", 10, 1000),
            T("2024-01-05", "ZZZZ11", "Desdobramento", 10, 0) with { EventFactor = 2 },
            T("2025-02-05", "ZZZZ11", "Bonificação", 4, 200),
            T("2025-03-05", "ZZZZ11", "Grupamento", 12, 0) with { EventFactor = 2 },
            T("2025-04-05", "ZZZZ11", "Amortização", 0, 60),
            T("2026-05-05", "ZZZZ11", "Venda", 8, 800)));
        Assert.Equal(760m, Row(r, 5).Cost);
        Assert.Equal(8m, Row(r, 5).Estimate);
    }

    [Fact]
    public void ExemptionIsOnlyForEligibleEquityAndLossesStayInTheirBucket()
    {
        var data = Data(T("2025-02-05", "TEST11", "Compra", 20, 300),
            T("2025-03-05", "TEST11", "Venda", 20, 120),
            T("2026-02-05", "ABCD3", "Compra", 10, 19000, 0, "Ações BR"),
            T("2026-03-05", "ABCD3F", "Venda", 10, 20000, 0, "Ações BR"));
        var settings = TaxInputs.Empty with
        {
            Openings = [new(2025, "common", 5)],
            Rights = [new("grant","2026-03-03","ABCD1","grant",6,0,0),
                new("note-1","2026-03-08","ABCD1F","sell",6,30,1)]
        };
        var r = Report(data, settings: settings);
        var row = Row(r, 3, "common");
        Assert.Equal(1000m, row.Exempt);
        Assert.Equal(5m, row.Used);
        Assert.Equal(3.60m, row.Estimate);
        Assert.Equal(180m, Row(r, 3).Remaining);
        Assert.Equal(20030m, r.AnnualSalesBrl);
        Assert.Equal(2, r.Calendar[2].Sales);
        Assert.Equal(0, Row(Report(data, settings: settings with { Openings = [new(2026, "fii", 0)] }), 1).Remaining);
    }

    [Fact]
    public void DocumentedFeesReplaceEstimatesAndExplicitZeroIsRespected()
    {
        var b = T("2026-01-05", "FUND11", "Compra", 10, 1000, 1);
        var s = T("2026-02-05", "FUND11", "Venda", 10, 1500);
        var data = Data(b, s);
        var i = TaxInputs.Empty with { EstimateFees = true };
        Assert.Equal(498.55m, Row(Report(data, settings: i), 2).Result);
        var actual = i with { Executions = [new(b.Id, 2, null, null), new(s.Id, 0, null, null)] };
        var row = Row(Report(data, settings: actual), 2);
        Assert.False(row.EstimatedFees);
        Assert.Equal(498m, row.Result);
        Assert.Equal(1, b.FeesBrl);
    }

    [Fact]
    public void SameDayNeedsBrokerAndOrderAndOnlyMatchedUnitsAreIntraday()
    {
        var b = T("2026-01-05", "ABCD3", "Compra", 30, 300, 3, "Ações BR");
        var s = T("2026-01-05", "ABCD3", "Venda", 10, 150, 1, "Ações BR");
        var data = Data(s, b, T("2026-02-05", "ABCD3", "Venda", 20, 250, 0, "Ações BR"));
        Assert.Null(Row(Report(data), 1, "day_trade").Result);
        var inputs = TaxInputs.Empty with { Executions = [new(b.Id, null, "A", 1), new(s.Id, null, "A", 2)] };
        var r = Report(data, settings: inputs);
        Assert.Equal(48m, Row(r, 1, "day_trade").Result);
        Assert.Equal(9.6m, Row(r, 1, "day_trade").Estimate);
        Assert.Equal(202m, Row(r, 2, "common").Cost);
        Assert.Equal(48m, Row(r, 2, "common").Exempt);
    }

    [Fact]
    public void RightsAreSuggestedButNotBookedWithoutEvidence()
    {
        var data = Data(T("2026-03-10", "VAMO3", "Compra", 1000, 3500, 0, "Ações BR"),
            T("2026-03-11", "VAMO3", "Compra", 500, 1700, 0, "Ações BR"));
        Assert.Equal(146, Report(data).Assessment!.SuggestedRights);
        Assert.Null(Report(data).AnnualSalesBrl);
        var credit = new TaxRight("A", "2026-03-11", "VAMO1", "grant", 146, 0, 0);
        var sale = new TaxRight("B", "2026-03-15", "VAMO1F", "sell", 146, 20, .05m);
        foreach (var bad in new TaxRight[][] { [sale], [credit,credit], [credit,sale with { Quantity=147 }],
            [credit,sale with { Date="2026-12-26" }], [credit,sale with {Ticker="VAMO3"}] })
            Assert.Throws<InvalidDataException>(() => Report(data, settings: TaxInputs.Empty with { Rights = bad }));
        var r = Report(data, settings: TaxInputs.Empty with { Rights = [sale, credit] });
        Assert.Null(r.Assessment!.SuggestedRights);
        Assert.Equal(19.95m, Row(r, 3, "common").Result);
        Assert.Equal(2.99m, Row(r, 3, "common").Estimate);
    }

    [Fact]
    public void CurrentYearReconciliationIsPartialAndExcludesFutureDates()
    {
        var data = Data(T("2026-12-28", "LATE11", "Compra", 1, 5));
        var file = new TaxFile15(2026, 1, "BR", [new("S", "FIIs", "FUND11", null, "11111111111111", "22222222222222", "P", 10, 10, 10, 0, 0, 1, 1)], [], []);
        var report = TaxReconciliation.Build(data, "u", file, Today);
        Assert.Contains("Parcial até 25/12", report.Sections[0].Rows.Single().Detail);
        var verified = report.Sections[0].Rows.Single().Property!;
        Assert.Equal("22222222222222", verified.Issuer);
        Assert.Equal(1m, verified.Units);
        Assert.Equal(10m, verified.Closing);
        var mismatch = file with { Statements = [file.Statements[0] with { ClosingBrl = 99 }] };
        Assert.Null(TaxReconciliation.Build(data, "u", mismatch, Today).Sections[0].Rows.Single().Property);
        Assert.DoesNotContain("LATE11", report.ReconciliationTemplate);
        Assert.Empty(report.Sections[4].Rows);
        Assert.Empty(report.Assessment!.Holdings);
        Assert.Empty(report.Assessment.Choices);
        Assert.Equal(12, report.Assessment.Periods.Length);
        Assert.Throws<InvalidDataException>(() => TaxReconciliation.Build(data, "u", file with
        {
            Adjustments = [new("S", 12, "common", "note", 0, 0, 0, 0)]
        }, new(2026, 5, 31)));
        Assert.DoesNotContain("Saldos", TaxReconciliation.Build(data, "u", file, Today, "off").Sections.Select(s => s.Title));
    }

    [Fact]
    public void ClosingZeroDoesNotHideOpeningCostAndUnitsAreReviewedSeparately()
    {
        var buy = T("2024-04-04", "TEST11", "Compra", 40, 400, 2, "Ações BR");
        var sell = T("2025-02-03", "TEST11", "Venda", 40, 500, 1, "Ações BR");
        var report = Report(Data(sell, buy), 2025);
        var position = Assert.Single(report.Assessment!.Holdings);
        Assert.Equal(402m, position.Opening);
        Assert.Equal(0m, position.Closing);
        Assert.Equal(0m, position.Units);
        Assert.Null(position.Average);
        Assert.Equal(97m, Row(report, 2, "common").Result);
        Assert.Equal(0m, Row(report, 2, "common").Exempt);
        Assert.Contains(report.Assessment.Periods[1].Warnings, w => w.Contains("ReVar"));
    }

    [Fact]
    public void OrphanFeesDoNotBlockNewSettingsAndLaterFeesAreNotLost()
    {
        var buy = T("2026-01-02", "FUND11", "Compra", 1, 100);
        var snapshot = Data(buy);
        var inputs = TaxInputs.Empty with { Executions = [new("gone", 2, null, null), new(buy.Id, 1, null, null)] };
        Assert.Throws<InvalidDataException>(() => inputs.Validate(snapshot, Today));
        var filtered = TaxReport.Build(snapshot, "u", 2025, Today, inputs).Assessment!.Inputs;
        Assert.Equal(buy.Id, Assert.Single(filtered.Executions).Transaction);
        Assert.Equal(101m, Assert.Single(Report(snapshot, settings: filtered).Assessment!.Holdings).Closing);
    }

    // Receita Federal: Bolsa de valores / Isenções and Cálculo e Pagamento do Imposto.
    // Same numbers as the worked examples, moved to the supported calendar years.
    [Theory]
    [InlineData(2025)]
    [InlineData(2026)]
    public void ReceitaFederalExamplesMatchTheLedgerAndSimulation(int year)
    {
        var data = Data(
            T($"{year}-01-10", "ABCD3", "Compra", 100, 2000, 1.25, "Ações BR"),
            T($"{year}-01-26", "ABCD3", "Venda", 100, 3000, 2, "Ações BR"),
            T($"{year}-01-10", "WXYZ3", "Compra", 1000, 50000, 15, "Ações BR"),
            T($"{year}-02-26", "WXYZ3", "Venda", 1000, 60000, 18, "Ações BR"));
        var settings = TaxInputs.Empty with
        {
            Openings = [new(year, "common", 0)],
            Receipts = [new(year, 1, 0, 0, 0, 0, 0), new(year, 2, 3, 0, 0, null, null)]
        };
        var report = Report(data, year, settings);
        var jan = Row(report, 1, "common");
        Assert.Equal(996.75m, jan.Result);
        Assert.Equal(996.75m, jan.Exempt);
        Assert.Equal(0m, jan.Estimate);
        var feb = Row(report, 2, "common");
        Assert.Equal(50015m, feb.Cost);
        Assert.Equal(9967m, feb.Result);
        Assert.Equal(1495.05m, feb.Estimate);
        var tax = report.Assessment!.Periods[1].Settlement!;
        Assert.Equal(3m, tax.CreditUsed);
        Assert.Equal(1492.05m, tax.Principal);
        Assert.Null(tax.Outstanding);
        Assert.False(tax.Provisional);
        var simulation = new TaxScenario(year, 2, "stock", 60000, 50015, 18, 0).Calculate(Today);
        Assert.Equal(feb.Estimate, simulation!.EstimatedBeforeCredits);
    }

    [Fact]
    public void IntradayFundUsesSingleFiiBucketAndCannotSpendGeneralLoss()
    {
        var b = T("2025-01-03", "TEST11", "Compra", 10, 100);
        var s = T("2025-01-03", "TEST11", "Venda", 10, 130);
        var inputs = TaxInputs.Empty with
        {
            Executions = [new(b.Id, null, "A", 1), new(s.Id, null, "A", 2)],
            Openings = [new(2025, "day_trade", 100), new(2025, "fii", 10)]
        };
        var r = Report(Data(s, b), 2025, inputs);
        Assert.Equal(30m, Row(r, 1).Result);
        Assert.Equal(4m, Row(r, 1).Estimate);
        Assert.Equal(100m, Row(r, 1, "day_trade").Remaining);
        Assert.Equal(0m, Row(r, 1, "day_trade").Result);
    }

    [Fact]
    public void DocumentedRetentionsAndDarfMinimumAreNotDoubleCounted()
    {
        var data = Data(T("2024-12-05", "TEST11", "Compra", 3, 300),
            T("2025-01-03", "TEST11", "Venda", 1, 120),
            T("2025-02-03", "TEST11", "Venda", 1, 140),
            T("2025-03-03", "TEST11", "Venda", 1, 140));
        var unconfirmed = Report(data, 2025).Assessment!.Periods;
        Assert.Null(unconfirmed[0].Settlement!.Withheld);
        Assert.Null(unconfirmed[1].Settlement!.Principal);
        var settings = TaxInputs.Empty with
        {
            Openings = [new(2025, "fii", 0)],
            Receipts = [new(2025, 1, null, null, 5, 0, 3), new(2025, 2, null, null, 0, 10, null), new(2025, 3, null, null, 0, null, null)]
        };
        var periods = Report(data, 2025, settings).Assessment!.Periods;
        Assert.Equal(1m, periods[0].Settlement!.CreditBalance);
        Assert.Equal(3m, periods[0].Settlement!.Deferred);
        Assert.Equal(1m, periods[1].Settlement!.CreditUsed);
        Assert.Equal(10m, periods[1].Settlement!.Principal);
        Assert.Equal(0m, periods[1].Settlement!.Outstanding);
        Assert.Equal(8m, periods[2].Settlement!.Deferred);
        Assert.Null(periods[2].Settlement!.Outstanding);
        Assert.Throws<InvalidDataException>(() => Report(data, 2025, settings with
        {
            Receipts = [new(2025, 1, 0, 0, 0, 0, 10)]
        }));
    }

    [Fact]
    public void TaxCreditsExpireButDeferredPrincipalSurvivesJanuary()
    {
        var data = Data(T("2025-11-05", "TEST11", "Compra", 2, 200),
            T("2025-12-05", "TEST11", "Venda", 1, 120), T("2026-01-05", "TEST11", "Venda", 1, 140));
        var r = Report(data, settings: TaxInputs.Empty with
        {
            Receipts = [new(2025, 12, 1, 0, 0, null, null), new(2026, 1, 0, 0, 0, null, null)]
        });
        var jan = r.Assessment!.Periods[0].Settlement!;
        Assert.Equal(0m, jan.CreditBalance);
        Assert.Equal(4m, jan.PreviousSmall);
        Assert.Equal(12m, jan.Principal);
    }

    [Fact]
    public void ClosedPositionsDoNotLeakIntoSubsequentPropertySchedules()
    {
        var data = Data(
            T("2021-05-03", "FUND11", "Compra", 20, 200),
            T("2022-04-04", "FUND11", "Desdobramento", 20, 0) with { EventFactor = 2 },
            T("2022-05-10", "FUND11", "Venda", 40, 300),
            T("2025-01-08", "TEST3", "Venda", 10, 500, 0, "Ações BR"),
            T("2025-01-08", "TEST3", "Compra", 10, 400, 0, "Ações BR"));
        var previous = Report(data, 2025);
        Assert.Null(Row(previous, 1, "day_trade").Result);
        Assert.Null(Row(previous, 1, "common").Result);
        Assert.Equal(0m, Assert.Single(previous.Assessment!.Holdings).Closing);
        var current = Report(data);
        Assert.Empty(current.Assessment!.Holdings);
        Assert.Empty(current.Sections.Single(s => s.Title == "Bens e Direitos").Rows);
        Assert.Null(Row(current, 1, "common").Estimate);
    }

    [Fact]
    public async Task ChangesArePrivate()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized,
            (await client.PutAsync("/api/v1/portfolio/tax-report/inputs", null)).StatusCode);
    }
}
