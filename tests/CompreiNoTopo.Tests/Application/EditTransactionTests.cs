using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public class EditTransactionTests
{
    const string Uid = "u", Plan = "PREV-IFM-B3";

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 6, 10, 15, 0, 0, TimeSpan.Zero);
    }

    static PortfolioTransaction Row(string id, string date, string type, string ticker, double? quantity, double price, double total,
        string assetClass = "Ações BR", string group = "Negociação", string? externalId = null, double? factor = null) =>
        new(id, Uid, date, group, type, ticker, assetClass, quantity, price, total, 0, "Confirmado", "",
            CreatedAt: "2026-06-01T00:00:00.0000000+00:00", UpdatedAt: "2026-06-01T00:00:00.0000000+00:00",
            ExternalId: externalId, EventFactor: factor);

    static PortfolioUseCasesTests.FakePortfolioRepository Book(params PortfolioTransaction[] rows)
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        repo.Transactions.AddRange(rows);
        return repo;
    }

    static readonly PortfolioTransaction Buy = Row("buy", "2026-01-15", "Compra", "ABCD3", 10, 10, 100),
        Sale = Row("sale", "2026-03-10", "Venda", "ABCD3", 4, 12, 48),
        Other = Row("other", "2026-01-20", "Compra", "WXYZ3", 5, 20, 100);

    static EditTransactionRequest Same(PortfolioTransaction t) => new(t.Date, t.Type, t.Quantity, t.UnitPrice, t.TotalBrl, t.FeesBrl, t.Notes);

    static async Task<EditTransactionResponse> Edit(PortfolioUseCasesTests.FakePortfolioRepository repo, string id,
        EditTransactionRequest body, string key = "k")
    {
        var attempt = PortfolioAttempt.Create(key, EditTransactionUseCase.Action, EditTransactionUseCase.Intent(id, body), repo.Revision);
        var (found, error, data) = await new EditTransactionUseCase(repo, repo, repo, clock: new Clock(), sources: IfmStatementTests.Sources)
            .ExecuteAsync(Uid, id, body, attempt, default);
        Assert.True(found);
        return error == null ? data! : throw new ArgumentException(error);
    }

    static Task Delete(PortfolioUseCasesTests.FakePortfolioRepository repo, string id) =>
        new DeleteTransactionUseCase(repo, repo, repo, clock: new Clock(), sources: IfmStatementTests.Sources).ExecuteAsync(Uid, id, default);

    // Refused with this code, and nothing was written.
    static async Task Refused(PortfolioUseCasesTests.FakePortfolioRepository repo, string code, Func<Task> command, string? reason = null)
    {
        var (revision, rows) = (repo.Revision, repo.Transactions.ToList());
        var refusal = await Assert.ThrowsAsync<TransactionRefusedException>(command);
        Assert.Equal((code, reason), (refusal.Code, refusal.Reason));
        Assert.Equal(revision, repo.Revision);
        Assert.Equal(rows, repo.Transactions);
        Assert.Null(await repo.FindOperationAsync(Uid, "k", default));
    }

    [Fact]
    public async Task ADateInAnotherMonthMovesTheCashAndMatchesABookThatWasAlwaysRight()
    {
        var repo = Book(Buy, Sale, Other);
        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo, clock: new Clock());
        await reconcile.ExecuteAsync(Uid, default);
        var before = repo.Summary!;
        var other = repo.Assets.Single(a => a.Ticker == "WXYZ3");
        Assert.Equal((200m, 0m), (Cash(before, "2026-01"), Cash(before, "2026-02")));

        var result = await Edit(repo, "buy", Same(Buy) with { Date = "2026-02-10" });
        Assert.Equal("edit", result.Receipt!.Action);
        Assert.Equal(("buy", 19L), (result.Receipt.TransactionId, result.Receipt.Revision!.Value));
        Assert.Equal(Buy with { Date = "2026-02-10", UpdatedAt = result.Transaction.UpdatedAt }, result.Transaction);
        Assert.Equal(["buy", "sale", "other"], repo.Transactions.Select(t => t.Id));
        Assert.Equal([Sale, Other], repo.Transactions.Skip(1));
        Assert.Equal((100m, 100m), (Cash(repo.Summary!, "2026-01"), Cash(repo.Summary!, "2026-02")));
        static string Text(PortfolioAsset asset) => System.Text.Json.JsonSerializer.Serialize(asset with { UpdatedAt = null });
        Assert.Equal(Text(other), Text(repo.Assets.Single(a => a.Ticker == "WXYZ3")));

        // The returns are chained again from the first month that changed, not carried over.
        Assert.NotEqual(before.Returns!.Revision, repo.Summary!.Returns!.Revision);
        var right = Book(Buy with { Date = "2026-02-10" }, Sale, Other);
        await new ReconcilePortfolioUseCase(right, right, right, clock: new Clock()).ExecuteAsync(Uid, default);
        Assert.Equal(right.Summary!.Returns!.Revision, repo.Summary.Returns.Revision);
        Assert.Equal(right.Summary.Returns.Portfolio.Points, repo.Summary.Returns.Portfolio.Points);
        Assert.Equal(right.Assets.Select(a => (a.Ticker, a.Quantity, a.AvgPrice, a.InvestedBrl, a.BalanceBrl)),
            repo.Assets.Select(a => (a.Ticker, a.Quantity, a.AvgPrice, a.InvestedBrl, a.BalanceBrl)));

        static decimal Cash(PortfolioConsolidatedSummary summary, string month) =>
            summary.Returns!.Portfolio.Points.Single(p => p.Input.Month == month).Input.Flow ?? 0;
    }

    [Fact]
    public async Task ValuesTypeFeesAndNotesReplaceTheOldOnesAndTheGroupFollowsTheType()
    {
        var repo = Book(Buy, Other);
        await Edit(repo, "buy", new("2026-01-15", "Compra", 20, 11, 220.004, 1.5, " corrigido "));
        var row = repo.Transactions[0];
        Assert.Equal((20, 11, 220, 1.5, "corrigido"), (row.Quantity, row.UnitPrice, row.TotalBrl, row.FeesBrl, row.Notes));
        Assert.Equal((20, 221.5), (repo.Assets.Single(a => a.Ticker == "ABCD3").Quantity, repo.Assets.Single(a => a.Ticker == "ABCD3").InvestedBrl));
        await Edit(repo, "buy", new("2026-01-15", "Dividendo", null, null, 5, 0, ""), "k2");
        Assert.Equal(("Dividendo", "Renda", (double?)null), (repo.Transactions[0].Type, repo.Transactions[0].Group, repo.Transactions[0].Quantity));
        Assert.DoesNotContain(repo.Assets, a => a.Ticker == "ABCD3");
    }

    [Fact]
    public async Task SellingTheWholePositionIsAllowedAndSellingMoreIsNot()
    {
        var repo = Book(Buy, Sale, Other);
        await Refused(repo, "position_oversold", () => Edit(repo, "sale", Same(Sale) with { Quantity = 10.5 }));
        await Refused(repo, "position_oversold", () => Edit(repo, "buy", Same(Buy) with { Quantity = 3 }));
        await Refused(repo, "position_oversold", () => Edit(repo, "buy", Same(Buy) with { Type = "Venda" }));
        // Bought after it was sold: the final quantity is right and the history is not.
        await Refused(repo, "position_oversold", () => Edit(repo, "buy", Same(Buy) with { Date = "2026-03-11" }));
        await Refused(repo, "position_oversold", () => Delete(repo, "buy"));
        await Edit(repo, "sale", Same(Sale) with { Quantity = 10, TotalBrl = 120 });
        Assert.DoesNotContain(repo.Assets, a => a.Ticker == "ABCD3");
        // The same day still counts: a purchase comes before a sale.
        await Edit(repo, "buy", Same(Buy) with { Date = "2026-03-10" }, "k2");
    }

    [Fact]
    public async Task ABookThatAlreadySoldTooMuchCanBeCorrectedButNotMadeWorse()
    {
        var repo = Book(Buy with { Quantity = 3 }, Sale);
        await Edit(repo, "sale", Same(Sale) with { Date = "2026-03-12" }, "k1");
        await Refused(repo, "position_oversold", () => Edit(repo, "sale", Same(Sale) with { Quantity = 5 }, "k3"));
        await Edit(repo, "buy", Same(Buy) with { Quantity = 4 }, "k2");
        await Delete(repo, "sale");
    }

    [Fact]
    public async Task ASplitCountsBeforeTheSale()
    {
        var split = Row("split", "2026-02-01", "Desdobramento", "ABCD3", null, 0, 0, group: "Evento corporativo", factor: 2);
        var repo = Book(Buy, split, Row("sale", "2026-03-10", "Venda", "ABCD3", 20, 6, 120));
        await Refused(repo, "position_oversold", () => Edit(repo, "buy", Same(Buy) with { Date = "2026-02-02" }));
        await Refused(repo, "position_oversold", () => Delete(repo, "split"));
        await Edit(repo, "split", Same(split) with { Date = "2026-02-03" });
        Assert.Equal(2, repo.Transactions[1].EventFactor);
    }

    [Theory]
    [InlineData("ifm:1:2026-01:PREV-IFM-B3:participante", "Fluxo externo", "plan_statement")]
    [InlineData("ifm:1:2026-01:troca:entrada", "Conversão", "plan_statement")]
    [InlineData("ifm:1:2026-01:pendente", "Fluxo externo", "plan_pending")]
    [InlineData("inv10:1", "Negociação", "imported")]
    [InlineData("qualquer", "Negociação", "imported")]
    [InlineData(null, "Conversão", "conversion")]
    public async Task RowsThatAnotherSourceKeepsAreLockedForBothCommands(string? externalId, string group, string reason)
    {
        var repo = Book(Buy, Row("locked", "2026-01-31", "Compra", Plan, 1, 10, 10, "Previdência / Outros", group, externalId));
        await Refused(repo, "transaction_locked", () => Edit(repo, "locked", Same(repo.Transactions[1]) with { Notes = "x" }), reason);
        await Refused(repo, "transaction_locked", () => Delete(repo, "locked"), reason);
        await Edit(repo, "buy", Same(Buy) with { Date = "2026-02-10" });
    }

    [Fact]
    public async Task ARowThatWouldBreakAConversionIsRefused()
    {
        var repo = Book(Buy, Row("out", "2026-02-01", "Venda", "ABCD3", 10, 10, 100, group: "Conversão"),
            Row("in", "2026-02-01", "Compra", "EFGH3", 5, 20, 100, group: "Conversão"), Other);
        await Refused(repo, "conversion_broken", () => Edit(repo, "buy", Same(Buy) with { Date = "2026-02-01" }));
        await Refused(repo, "conversion_broken", () => Edit(repo, "buy", Same(Buy) with { Date = "2026-02-02" }));
        await Refused(repo, "conversion_broken", () => Edit(repo, "buy", Same(Buy) with { Quantity = 9 }));
        await Refused(repo, "conversion_broken", () => Delete(repo, "buy"));
        // The cost carried to the new ticker follows the correction.
        await Edit(repo, "buy", Same(Buy) with { TotalBrl = 90 });
        Assert.Equal((5, 90), (repo.Assets.Single(a => a.Ticker == "EFGH3").Quantity, repo.Assets.Single(a => a.Ticker == "EFGH3").InvestedBrl));
    }

    [Fact]
    public async Task APlanInUnitsStaysInUnits()
    {
        var manual = Row("p", "2026-01-31", "Aporte", Plan, 100, 10, 1000, "Previdência / Outros", "Fluxo externo");
        var repo = Book(manual, Other);
        repo.PlanQuotes.AddRange([new(Uid, Plan, new(2026, 1, 31), 10m), new(Uid, Plan, new(2026, 2, 28), 12m)]);
        await Refused(repo, "plan_units", () => Edit(repo, "p", Same(manual) with { Date = "2026-02-15" }));
        await Refused(repo, "plan_units", () => Edit(repo, "p", Same(manual) with { UnitPrice = 11 }));
        await Edit(repo, "other", Same(Other) with { Date = "2026-02-15" });
        Assert.Equal("plan_quote", repo.Assets.Single(a => a.Ticker == Plan).Pricing!.Method);
        await Edit(repo, "p", Same(manual) with { Date = "2026-02-28", UnitPrice = 12, TotalBrl = 1200 }, "k2");
        Assert.Equal("plan_quote", repo.Assets.Single(a => a.Ticker == Plan).Pricing!.Method);
    }

    [Fact]
    public async Task PrincipalPaidBackKeepsItsContract()
    {
        var paper = Row("paper", "2026-01-10", "Compra", "DEB-A", 1, 1000, 1000, "Renda Fixa") with { CustomProductId = "c" };
        var back = Row("back", "2026-04-10", "Amortização", "DEB-A", null, 0, 100, "Renda Fixa", "Evento corporativo");
        var repo = Book(paper, back, Other);
        repo.Products.Add(new("c", Uid, "DEB-A", "Papel", "Renda Fixa", "Banco", "pct_cdi", 100) { Payments = "amortizacao" });
        await Refused(repo, "amortization_unmatched", () => Delete(repo, "paper"));
        await Refused(repo, "amortization_unmatched", () => Edit(repo, "paper", Same(paper) with { Type = "Dividendo" }));
        await Refused(repo, "amortization_unmatched", () => Edit(repo, "other", Same(Other) with { Type = "Amortização" }));
        await Edit(repo, "back", Same(back) with { Date = "2026-05-10", TotalBrl = 150 });
        Assert.Equal("c", repo.Transactions[0].CustomProductId);
    }

    [Fact]
    public async Task ARowWithoutQuantityKeepsItButAPurchaseCannotLoseItsOwn()
    {
        var money = Row("money", "2026-01-10", "Compra", "CDB-A", null, 0, 1000, "Renda Fixa");
        var repo = Book(money, Buy);
        await Edit(repo, "money", Same(money) with { Date = "2026-02-10" });
        await Assert.ThrowsAsync<ArgumentException>(() => Edit(repo, "buy", Same(Buy) with { Quantity = null }, "k2"));
        await Assert.ThrowsAsync<ArgumentException>(() => Edit(repo, "buy", Same(Buy) with { TotalBrl = double.NaN }, "k3"));
    }

    [Fact]
    public async Task APendingProjectionBlocksTheEdit()
    {
        var repo = Book(Buy);
        repo.CoverageOverride = new(17, 16, 1, 0, 0, true, "pending") { ReadToken = "fake" };
        await Assert.ThrowsAsync<PortfolioConflictException>(() => Edit(repo, "buy", Same(Buy)));
    }
}
