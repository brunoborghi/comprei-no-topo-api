using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class TaxReportTests
{
    static PortfolioTransaction Tx(string id, string ticker, string type, double qty, string kind = "Renda Fixa",
        string day = "2025-02-01") => new(Guid.NewGuid().ToString(), "u", day, "Negociação", type, ticker,
        kind, qty, 123.45, qty * 123.45, 0, "Confirmado", "privado", id);
    static PortfolioSnapshot Data(params PortfolioTransaction[] rows) =>
        new("u", [], [.. rows], [], [], [], new(), "", Coverage: new(1, 1, rows.Length, 0, 0, true, "current"));
    static TaxReport Report(PortfolioSnapshot data, int year = 2025) => TaxReport.Build(data, "u", year, new(2026, 6, 1));

    [Fact]
    public async Task ReportRequiresAuthentication()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/api/v1/portfolio/tax-report?year=2025");
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void SeparateContractsNoUnitsOrPayment()
    {
        var data = Data(Tx("A", "CDB", "Compra", 10), Tx("B", "CDB", "Compra", 10),
            Tx("A", "CDB", "Venda", 10), Tx("B", "CDB", "Venda", 4), Tx("C", "RDB", "Compra", 10),
            Tx("D", "LCI", "Compra", 10), Tx("E", "LCA", "Compra", 10), Tx("F", "Debênture", "Compra", 10),
            Tx("G", "Tesouro", "Compra", 10, "Tesouro"));
        foreach (var id in new[] { "A", "B" }) data.CustomProducts.Add(new(id, "u", "CDB", "CDB", "CDB", "Banco X", "CDI", 100));
        var sections = Report(data).Sections;
        Assert.Empty(sections[0].Rows);
        Assert.DoesNotContain("CDB", sections[0].Csv);
        Assert.Equal(7, sections[1].Rows.Count);
        Assert.Contains(sections[1].Rows, r => r.Title.EndsWith("Banco X · A") && r.Detail.Contains("zerada"));
        Assert.Contains(sections[1].Rows, r => r.Title.EndsWith("Banco X · B") && r.Detail.Contains("parcial"));
        Assert.Equal(2, sections[2].Rows.Count);
        foreach (var row in sections[1].Rows)
        {
            Assert.Null(row.AmountBrl);
            Assert.Equal(row.Title + " — " + row.Detail, row.Copy);
            Assert.Contains(row.Detail + "\";;\r\n", sections[1].Csv);
            Assert.DoesNotContain("123", row.Copy);
            Assert.DoesNotContain("10", row.Copy);
        }
        Assert.Equal(10d, data.Transactions[0].Quantity);
    }

    [Fact]
    public void CalendarTracksSalesWithoutInferringTaxOrConvertingUnknownValues()
    {
        var sale = Tx("A", "TEST3", "Venda", 2, "Ações BR", "2025-02-25");
        var result = Report(Data(sale, sale with { Ticker = "OTHER", Date = "2025-02-03" },
            sale with { Date = "2025-03-11", Status = "Pendente" },
            sale with { Date = "2025-04-10", Currency = "USD" },
            Tx("B", "CDB", "Venda", 2), Tx("A", "TEST3", "Dividendo", 1, "Ações BR")));
        Assert.Equal(new DateOnly(2025, 12, 31), result.AsOf);
        Assert.Equal(12, result.Calendar.Length);
        Assert.Null(result.AnnualSalesBrl);
        Assert.Equal(246.90m, Report(Data(sale)).AnnualSalesBrl);
        Assert.Equal(246.90m, Report(Data(sale)).Sections[0].Rows[0].Origin!.RecordedBrl);
        Assert.Equal(4, result.Sections[3].Rows.Count);
        Assert.Equal("2025-04-10", result.Sections[3].Rows.First().Origin?.Date);
        Assert.DoesNotContain("CDB", result.Sections[3].Csv);
        Assert.Equal(new TaxMonth(1, 0, null), result.Calendar[0]);
        Assert.Equal(new TaxMonth(2, 2, 493.80m), result.Calendar[1]);
        Assert.Equal(new TaxMonth(3, 1, null), result.Calendar[2]);
        Assert.Equal(new TaxMonth(4, 1, null), result.Calendar[3]);
        Assert.All(result.Sections[0].Rows, line =>
        {
            Assert.Null(line.AmountBrl);
            Assert.Single(line.Origin!.Sales!);
        });
        Assert.Contains(result.Sections[2].Rows, x => x.Origin?.Kind == "Resgate a conferir");
        Assert.Equal(6, Report(Data(), 2026).Calendar.Length);
    }

    [Fact]
    public void AmbiguousContractCannotConfirmZero()
    {
        var report = Report(Data(Tx("X", "CDB", "Compra", 1), Tx("X", "CDB", "Venda", 1)));
        var line = Assert.Single(report.Sections[1].Rows);
        Assert.Contains("Contrato não identificado", line.Detail);
        Assert.DoesNotContain("zerada", line.Detail);
        Assert.Null(line.AmountBrl);
    }

    [Theory]
    [InlineData("Ações BR")]
    [InlineData("FIIs")]
    [InlineData("ETFs")]
    [InlineData("BDRs")]
    public void NoPresumedExemptionOrZero(string kind)
    {
        var data = Data(Tx("A", "ABCD3", "Venda", 1, kind), Tx("B", "FUT", "Venda", 1, kind, "2026-12-10"));
        var report = Report(data);
        var line = Assert.Single(report.Sections[0].Rows);
        Assert.Equal("unapproved", line.Status);
        Assert.Null(line.AmountBrl);
        Assert.DoesNotContain("FUT", report.Sections[1].Csv);
        Assert.Contains("sem regra", Report(data, 2026).Notice);
        Assert.Empty(Report(data, 2026).Sections[0].Rows);
    }

    [Fact]
    public void RejectForeignIncompleteStaleAndMalformed()
    {
        var row = Tx("a", "T", "Compra", 1);
        var data = Data(row);
        Assert.Throws<PortfolioConflictException>(() => Report(Data(row with { OwnerId = "b" })));
        Assert.Throws<PortfolioConflictException>(() => Report(Data(row with { Date = "?" })));
        Assert.Throws<PortfolioConflictException>(() => Report(data with { Coverage = data.Coverage! with { Complete = false } }));
        Assert.Throws<PortfolioConflictException>(() => Report(data with { Coverage = data.Coverage! with { Revision = 2 } }));
    }

    [Fact]
    public void EscapeCsvAndKeepUnknownOutsideMonthly()
    {
        var report = Report(Data(Tx("a", "T;\"", "Venda", 1, "=x")));
        Assert.Empty(report.Sections[0].Rows);
        Assert.Contains("'=x", report.Sections[1].Csv);
        Assert.Contains("T;\"\"", report.Sections[1].Csv);
        Assert.DoesNotContain("privado", report.Sections[1].Csv);
    }
}
