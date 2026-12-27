using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class TaxReconciliationTests
{
    static PortfolioSnapshot Data(params PortfolioTransaction[] rows) =>
        new("u", [], [.. rows], [], [], [], new(), "", Coverage: new(1, 1, rows.Length, 0, 0, true, "current"));
    static Statement15 A => new("A", "Ações BR", "TEST3", null, "11111111111111", "22222222222222", "p1", 100, 100, 100, 0, 0, 10, 10);
    static TaxFile15 FileA => new(2025, 1, "BR", [A], [], []);
    static TaxReport Run(TaxFile15 file, PortfolioSnapshot? snapshot = null, string? selection = null) =>
        TaxReconciliation.Build(snapshot ?? Data(), "u", file, new(2026, 6, 1), selection);
    static PortfolioTransaction Tx(string id, string kind, string day = "2025-06-10") =>
        new(id, "u", day, "Negociação", kind, "TEST3", "Ações BR", 10, 10, 100, 0, "Confirmado", "");
    static Entry15 Row(string id, string kind, int hour, string mode = "common") =>
        new("A", id, "nota", id, new(2025, 6, 10, hour, 0, 0, TimeSpan.FromHours(-3)), kind, mode, "vista", 100, 0, 0, 0, GrossBrl: 100);

    [Fact]
    public async Task Private()
    {
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();
        using var client = factory.CreateClient();
        using var response = await client.PostAsync("/api/v1/portfolio/tax-report/reconcile", null);
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void TwoBrokersDayTradeTransferAndClosure()
    {
        var data = Data(Tx("c", "Compra"), Tx("v", "Venda"), Tx("s", "Venda"));
        var source = A with { ClosingBrl = 0, ClosingUnits = 0, WithheldBrl = 1 };
        var dest = source with { Id = "B", PreviousDocument = "p2", Broker = "33333333333333", PreviousBrl = 0, OpeningBrl = 0, OpeningUnits = 0, WithheldBrl = 2 };
        var send = Row("out", "transfer_out", 12, "transfer") with { Transaction = null, Transfer = "ab", Units = 10 };
        var receive = send with { Statement = "B", Kind = "transfer_in", Execution = "in" };
        var file = FileA with
        {
            Statements = [source, dest],
            Entries = [
            Row("c","Compra",10,"day_trade"),Row("v","Venda",11,"day_trade") with {WithheldBrl=1},
            send,receive,Row("s","Venda",13) with {Statement="B",WithheldBrl=2}],
            Adjustments = [new("B", 6, "common", "recibo", 20, 2, 1, 3)]
        };
        var report = Run(file, data);
        Assert.All(report.Sections[0].Rows, x => Assert.Equal("matched", x.Status));
        Assert.Equal(2, report.Sections[0].Rows.Count);
        Assert.Equal(5, report.Sections[1].Rows.Count);
        Assert.Contains("IRRF R$ 1,00", report.Sections[1].Rows[1].Copy);
        Assert.Contains("IRRF R$ 2,00", report.Sections[1].Csv);
        Assert.Contains("recibo", report.Sections[3].Csv);
        Assert.All(report.Sections.SelectMany(x => x.Rows), x => Assert.Null(x.AmountBrl));
        Assert.Empty(report.Sections[4].Rows);
        Assert.Contains("day_trade", report.Sections[5].Csv);
        Assert.Contains("common", report.Sections[5].Csv);
        Assert.NotEmpty(Run(file with { Entries = file.Entries.Where(x => x != receive).ToArray() }, data).Sections[4].Rows);
        Assert.NotEmpty(Run(file with { Entries = file.Entries.Skip(1).ToArray() }, data).Sections[4].Rows);
    }

    [Theory]
    [InlineData("FIIs")]
    [InlineData("ETFs")]
    [InlineData("BDRs")]
    [InlineData("Previdência / Outros")]
    [InlineData("Renda Fixa")]
    [InlineData("Tesouro")]
    [InlineData("Stocks EUA")]
    [InlineData("Cripto")]
    public void PriorDocumentSurvivesNextYearsSale(string product)
    {
        var file = FileA with { Statements = [A with { Product = product, Contract = "lot" }] };
        var data = Data(Tx("later", "Venda", "2026-01-02") with { AssetClass = product, CustomProductId = "lot" });
        var report = Run(file, data);
        var row = Assert.Single(report.Sections[0].Rows);
        Assert.Equal("matched", row.Status);
        Assert.Contains("31/12 R$ 100,00", row.Copy);
        Assert.Contains(row.Detail, report.Sections[0].Csv);
        if (product == "Renda Fixa") Assert.DoesNotContain("unidades", row.Detail);
        Assert.DoesNotContain("later", report.ReconciliationTemplate!);
        Assert.Equal("incomplete", Run(file with { Statements = [file.Statements[0] with { ClosingBrl = 99 }] }, data).Sections[0].Rows.Single().Status);
    }

    [Fact]
    public void IncomeSplitAndAmortization()
    {
        var data = Data(Tx("d", "JCP") with { TotalBrl = 8 }, Tx("sp", "Desdobramento"), Tx("a", "Amortização") with { TotalBrl = 10 });
        var file = FileA with
        {
            Statements = [A with { IncomeBrl = 10, WithheldBrl = 2, ClosingUnits = 20, ClosingBrl = 90 }],
            Entries = [Row("d","JCP",10,"income") with {CostBrl=0,IncomeBrl=10,WithheldBrl=2,Payer="Fonte",Nature="JCP"},
              Row("sp","Desdobramento",11,"corporate") with {CostBrl=0,Units=10},
              Row("a","Amortização",13,"corporate") with {CostBrl=10,Units=0}]
        };
        Assert.Equal("matched", Run(file, data).Sections[0].Rows.Single().Status);
        Assert.Contains("JCP · fonte Fonte · bruto R$ 10,00", Run(file, data).Sections[2].Csv);
        Assert.NotEmpty(Run(file, data with { Transactions = [Tx("d", "JCP"), Tx("sp", "Desdobramento"), Tx("a", "Amortização") with { TotalBrl = 10 }] }).Sections[4].Rows);
    }

    [Fact]
    public void ForeignNeedsDocumentedFxAndRejectsEstimatedRate()
    {
        var data = Data(Tx("c", "Compra") with { AssetClass = "Stocks EUA", Currency = "USD" });
        var buy = Row("c", "Compra", 10, "investment") with { FxSource = "PTAX estimada" };
        var file = FileA with
        {
            Statements = [A with { Product = "Stocks EUA", ClosingBrl = 200, ClosingUnits = 20 }],
            Entries = [buy]
        };
        Assert.NotEmpty(Run(file, data).Sections[4].Rows);
        Assert.Empty(Run(file, data).Sections[5].Rows);
        var result = Run(file with { Entries = [buy with { FxSource = "document:nota-1" }] }, data);
        Assert.Equal("matched", result.Sections[0].Rows.Single().Status);
        Assert.Contains("document:nota-1", result.Sections[1].Csv);
    }

    [Fact]
    public void SameIssuerCdbFullAndPartialRedemptionsRemainDocumentary()
    {
        const string product = "Renda Fixa";
        var closed = A with
        {
            Product = product,
            Ticker = "CDB",
            Contract = "C1",
            ClosingBrl = 0,
            OpeningUnits = null,
            ClosingUnits = null,
            IncomeBrl = 10,
            WithheldBrl = 2
        };
        var partial = closed with
        {
            Id = "B",
            PreviousDocument = "p2",
            Contract = "C2",
            ClosingBrl = 60,
            IncomeBrl = 4,
            WithheldBrl = 0.8m
        };
        var first = Tx("full", "Venda") with
        {
            AssetClass = product,
            Ticker = "CDB",
            CustomProductId = "C1",
            TotalBrl = 110
        };
        var second = first with { Id = "part", CustomProductId = "C2", Quantity = 4, TotalBrl = 44 };
        var redemption = Row("full", "Venda", 10, "investment") with
        {
            GrossBrl = 110,
            IncomeBrl = 10,
            WithheldBrl = 2,
            Nature = "resgate",
            Payer = A.Issuer,
            Market = "banco"
        };
        var file = FileA with
        {
            Statements = [closed, partial],
            Entries = [redemption, redemption with { Statement = "B", Transaction = "part", Execution = "part",
                CostBrl = 40, GrossBrl = 44, IncomeBrl = 4, WithheldBrl = 0.8m }]
        };
        var report = Run(file, Data(first, second));
        Assert.Empty(report.Sections[4].Rows);
        Assert.Equal(2, report.Sections[0].Rows.Count);
        Assert.Contains("31/12 R$ 0,00", report.Sections[0].Rows[0].Copy);
        Assert.Contains("31/12 R$ 60,00", report.Sections[0].Rows[1].Copy);
        Assert.Contains("IRRF R$ 0,80", report.Sections[2].Csv);
        Assert.Equal(2, report.Sections[5].Rows.Count);
        Assert.All(report.Sections[5].Rows, row => Assert.Contains("sem apuração de imposto mensal", row.Copy));
        foreach (var section in report.Sections)
        {
            Assert.DoesNotContain("unidades", section.Csv);
            Assert.DoesNotContain("variação", section.Csv);
            Assert.All(section.Rows, row => Assert.Null(row.AmountBrl));
        }
        var wrongCurrency = Run(file, Data(first, second with { Currency = "USD" }));
        Assert.Equal("matched", wrongCurrency.Sections[0].Rows[0].Status);
        Assert.Equal("incomplete", wrongCurrency.Sections[0].Rows[1].Status);
        Assert.Single(wrongCurrency.Sections[5].Rows);
    }

    [Fact]
    public void MonthlyControlsNeverOffsetOtherModes()
    {
        var adjust = new Adjustment15("A", 1, "common", "recibo", 100, 1, 0, 0);
        var file = FileA with { Adjustments = [adjust, adjust, adjust with { Mode = "day_trade", PaidBrl = null }] };
        var result = Run(file);
        Assert.Empty(result.Sections[3].Rows);
        Assert.Equal(2, result.Sections[4].Rows.Count);
        Assert.All(result.Sections.SelectMany(x => x.Rows), row => Assert.Null(row.AmountBrl));
    }

    [Fact]
    public void CorporateFactorCannotBeReplacedByStatement()
    {
        var data = Data(Tx("sp", "Desdobramento") with { EventFactor = 3 });
        var file = FileA with
        {
            Statements = [A with { ClosingUnits = 20 }],
            Entries = [Row("sp", "Desdobramento", 10, "corporate") with { CostBrl = 0, Units = 10 }]
        };
        Assert.NotEmpty(Run(file, data).Sections[4].Rows);
        Assert.Empty(Run(file, data).Sections[5].Rows);
    }

    [Fact]
    public void GuardrailsAndCsv()
    {
        Assert.Throws<PortfolioConflictException>(() => TaxReconciliation.Build(Data(Tx("c", "Compra")), "other", FileA, new(2026, 6, 1)));
        Assert.Equal("IRPF-08.v1", Run(FileA, selection: "off").Version);
        Assert.Empty(Run(FileA, selection: "2025/FIIs").Sections[0].Rows);
        Assert.Empty(Run(FileA with { Year = 2024 }).Sections[0].Rows);
        Assert.Throws<PortfolioConflictException>(() => Run(FileA with { Revision = 2 }));
        Assert.Throws<InvalidDataException>(() => Run(FileA with { Statements = [A, A] }));
        Assert.Contains("incomplete", Run(FileA with { Statements = [A with { PreviousBrl = null }] }).Sections[0].Csv);
        Assert.Contains("incomplete", Run(FileA with { Statements = [A with { WithheldBrl = 1 }] }).Sections[0].Csv);
        Assert.Equal("Ano;Exercício;Versão;Seção;Item;Estado;Detalhe;Valor fiscal BRL\r\n" +
            "2025;2026;IRPF-15.v1;\"Saldos\";\"Ações BR · TEST3 · 11111111111111 · emissor 22222222222222 · informe A\";matched;\"Documento anterior p1 · abertura R$ 100,00 · 31/12 R$ 100,00 · informe R$ 100,00 · renda R$ 0,00 · IRRF R$ 0,00 · unidades 10 → 10 (informe 10) · Conferência documental sem diferença.\";\r\n",
            Run(FileA).Sections[0].Csv);
        var json = JsonSerializer.Serialize(FileA, JsonSerializerOptions.Web);
        Assert.Equal("IRPF-15.v1", Run(JsonSerializer.Deserialize<TaxFile15>(json, JsonSerializerOptions.Web)!).Version);
    }
}
