using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// Interest and principal paid by a contract reach the tax report under that contract.
public class FixedIncomeTaxReportTests
{
    static readonly DateOnly Today = new(2026, 6, 1);

    static PortfolioTransaction Tx(string id, string type, string day, double total, double? quantity = null, string? contract = null) =>
        new(id, "u", day, "Negociação", type, "DEB-X", "Renda Fixa", quantity, null, total, 0, "Confirmado", "", contract,
            contract == null ? null : new("prefixado", 12));

    static PortfolioTransaction Buy(double? quantity = null, double total = 1000) => Tx("c", "Compra", "2025-01-06", total, quantity, "p");

    static PortfolioSnapshot Data(string? payments, string? regime, params PortfolioTransaction[] rows) =>
        new("u", [], [.. rows], [new("p", "u", "DEB-X", "Debênture X", "Debênture", "Emissor X", "prefixado", 12, regime, Payments: payments)],
            [], [], new(), "", Coverage: new(1, 1, rows.Length, 0, 0, true, "current"));

    static TaxReport Report(PortfolioSnapshot data, int year = 2025) => TaxReport.Build(data, "u", year, Today);
    static TaxSection Property(TaxReport r) => r.Sections.Single(s => s.Title == "Bens e Direitos");
    static TaxSection Income(TaxReport r) => r.Sections.Single(s => s.Title == "Rendimentos");

    [Fact]
    public void InterestIsReportedUnderTheContractWithTheTaxOfItsOwnTerms()
    {
        var rows = new[] { Buy(), Tx("j", "Rendimento", "2025-07-15", 50) };
        var report = Report(Data("juros_periodicos", null, rows));

        // One contract, one line, although the payment does not repeat the contract.
        var property = Assert.Single(Property(report).Rows);
        Assert.Equal("p", property.Origin!.Contract);
        Assert.Contains("Posição nos lançamentos", property.Detail);
        Assert.DoesNotContain("Contrato não identificado", property.Detail);

        var line = Assert.Single(Income(report).Rows);
        Assert.Equal(("p", "Emissor X", "Rendimento", 50m), (line.Origin!.Contract, line.Origin.Institution, line.Origin.Kind, line.RecordedIncome));
        // 190 days.
        Assert.Equal(new TaxPayment(50, 0, 50, 20, 10, 0), line.Payment);
        Assert.Contains("IR estimado R$ 10,00", line.Detail.Replace(' ', ' '));
        Assert.Null(line.AmountBrl);
        Assert.Equal("incomplete", line.Status);

        Assert.Equal(new TaxPayment(50, 0, 50, 0, 0, 0), Assert.Single(Income(Report(Data("juros_periodicos", "isento", rows))).Rows).Payment);
    }

    [Fact]
    public void AnAmortizationIsPrincipalAndOnlyWhatExceedsItIsIncome()
    {
        var partial = Report(Data("amortizacao", null, Buy(), Tx("a", "Amortização", "2025-07-15", 200)));
        Assert.Contains("Principal devolvido em parte", Assert.Single(Property(partial).Rows).Detail);
        var line = Assert.Single(Income(partial).Rows);
        Assert.Equal(new TaxPayment(200, 200, 0, 0, 0, 0), line.Payment);
        Assert.Null(line.RecordedIncome);
        Assert.Equal("Amortização", line.Origin!.Kind);

        // Nothing left to own: the year still shows the paper, the next one does not.
        var whole = Data("amortizacao", null, Buy(10), Tx("a", "Amortização", "2025-07-15", 1030));
        Assert.Contains("Principal devolvido por inteiro", Assert.Single(Property(Report(whole)).Rows).Detail);
        line = Assert.Single(Income(Report(whole)).Rows);
        Assert.Equal(new TaxPayment(1030, 1000, 30, 20, 6, 0), line.Payment);
        Assert.Equal(30m, line.RecordedIncome);
        Assert.Empty(Property(Report(whole, 2026)).Rows);
        Assert.Empty(Income(Report(whole, 2026)).Rows);
    }

    [Fact]
    public void TheEstimateOfTheBookWinsOverTheOneMadeHere()
    {
        var data = Data("juros_periodicos", null, Buy(), Tx("j", "Rendimento", "2025-07-15", 50));
        var ledger = new FixedIncomeLedger(Today, [], [], [], 0, 0, null, false,
            [new("j", new(2025, 7, 15), "Rendimento", 50, 0, 50, 19.5, 9.75, 0, 40.25)]);
        data.Assets.Add(new("a", "u", "DEB-X", "DEB-X", "Renda Fixa", "", "BRL", 1, 1, 1, 1, 1, 1, CustomProductId: "p", FixedIncome: ledger));
        data = data with { Coverage = data.Coverage! with { AssetCount = 1 } };
        Assert.Equal(new TaxPayment(50, 0, 50, 19.5m, 9.75m, 0), Assert.Single(Income(Report(data)).Rows).Payment);
    }

    [Fact]
    public void WhatTheContractDoesNotSayStaysAsItWas()
    {
        var rows = new[] { Buy(), Tx("j", "Rendimento", "2025-07-15", 50), Tx("a", "Amortização", "2025-08-15", 100) };
        foreach (var payments in new[] { null, "bullet" })
        {
            var report = Report(Data(payments, null, rows));
            Assert.Equal(2, Property(report).Rows.Count);
            Assert.All(Property(report).Rows, r => Assert.Contains("Histórico insuficiente", r.Detail));
            var line = Assert.Single(Income(report).Rows);
            Assert.Null(line.Payment);
            Assert.Null(line.Origin!.Contract);
            Assert.DoesNotContain("payment", System.Text.Json.JsonSerializer.Serialize(line, System.Text.Json.JsonSerializerOptions.Web));
        }
        // Interest alone does not make principal come back, and an unconfirmed payment has no estimate.
        Assert.Contains("Histórico insuficiente", Assert.Single(Property(Report(Data("juros_periodicos", null, rows))).Rows).Detail);
        var pending = Report(Data("juros_periodicos", null, rows[0], rows[1] with { Status = "Pendente" }));
        Assert.Null(Assert.Single(Income(pending).Rows).Payment);
        // An amount nobody can own is not estimated, and does not break the report.
        Assert.Null(Assert.Single(Income(Report(Data("juros_periodicos", null, rows[0], rows[1] with { TotalBrl = 1e30 }))).Rows).Payment);
        // Two contracts under one ticker: a payment that names neither belongs to neither.
        var second = Buy() with { Id = "c2", CustomProductId = "q" };
        Assert.Contains(Property(Report(Data("juros_periodicos", null, rows[0], second, rows[1]))).Rows, r => r.Origin!.Contract == null);
    }

    static TaxFile15 File(double income, params Entry15[] entries) => new(2025, 1, "BR",
        [new("A", "Renda Fixa", "DEB-X", "p", "11111111111111", "22222222222222", "p1", 1000, 1000, 1000 - entries.Where(e => e.Kind == "Amortização").Sum(e => e.CostBrl),
            (decimal)income, entries.Sum(e => e.WithheldBrl))], entries, []);
    static Entry15 Entry(string id, string kind, decimal cost, decimal income, decimal withheld) => new("A", id, "nota", id,
        new(2025, 7, 15, 10, 0, 0, TimeSpan.FromHours(-3)), kind, kind == "Amortização" ? "corporate" : "income", "banco", cost, 0, withheld, income,
        "22222222222222", "juros", Units: 0);
    static string Status(PortfolioSnapshot data, TaxFile15 file) =>
        TaxReconciliation.Build(data, "u", file, Today).Sections[0].Rows.Single().Status;

    [Fact]
    public void TheReconciliationFindsThePaymentsUnderTheContract()
    {
        var buy = Buy() with { Date = "2024-01-05" };
        var interest = Tx("j", "Rendimento", "2025-07-15", 50);
        var data = Data("amortizacao", null, buy, interest);
        // The ledger may hold the gross amount, as the balance reads it, or the net one that reached the account.
        Assert.Equal("matched", Status(data, File(50, Entry("j", "Rendimento", 0, 50, 10))));
        Assert.Equal("matched", Status(data, File(60, Entry("j", "Rendimento", 0, 60, 10))));
        Assert.Equal("incomplete", Status(data, File(70, Entry("j", "Rendimento", 0, 70, 10))));
        Assert.Equal("incomplete", Status(Data(null, null, buy, interest), File(50, Entry("j", "Rendimento", 0, 50, 10))));

        var amortization = Data("amortizacao", null, buy, Tx("a", "Amortização", "2025-07-15", 230));
        Assert.Equal("matched", Status(amortization, File(30, Entry("a", "Amortização", 200, 30, 6))));
        Assert.Equal("incomplete", Status(amortization, File(20, Entry("a", "Amortização", 200, 20, 6))));
        var plain = Data("amortizacao", null, buy, Tx("a", "Amortização", "2025-07-15", 200));
        Assert.Equal("matched", Status(plain, File(0, Entry("a", "Amortização", 200, 0, 0))));
        Assert.Contains("\"contract\": \"p\"", TaxReconciliation.Template(plain, 2025));
    }
}
