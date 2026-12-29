using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

// A plan first entered in reais, one row a month, becomes rows in plan units in one revision.
public class MigrateStatementTests
{
    const string Uid = "owner", Old = "PREV-IFM-B3", Class = "Previdência / Outros";
    static MemoryStream Pdf(byte marker = 1) => new([37, 80, 68, 70, 45, marker]);

    // The December statement only exists in January. The others are read on a fixed day too.
    sealed class Clock(int year, int month, int day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(year, month, day, 15, 0, 0, TimeSpan.Zero);
    }

    static ImportStatementUseCase UseCase(PortfolioUseCasesTests.FakePortfolioRepository repo, List<StatementBlock>? blocks = null) =>
        new(repo, repo, repo, new IfmStatementTests.Reader(IfmStatementTests.Words(blocks ?? IfmStatementTests.Blocks())),
            IfmStatementTests.Sources, clock: blocks == null ? new Clock(2026, 12, 20) : new Clock(2027, 1, 5));

    static PortfolioAttempt Attempt(string id, MemoryStream pdf, long revision, bool migrate = true) =>
        PortfolioAttempt.Create(id, ImportStatementUseCase.Action, ImportStatementUseCase.Intent(null, pdf, migrate), revision);

    static PortfolioTransaction Row(string id, string date, double total, string type = "Compra", string ticker = Old) =>
        new(id, Uid, date, "Negociação", type, ticker, ticker == Old ? Class : "Ações BR", 1, total, total, 0, "Confirmado", "",
            ExternalId: "inv10:" + id);

    // The statement holds May to November, 1000 a month. December is not published yet.
    static PortfolioUseCasesTests.FakePortfolioRepository Legacy(double may = 1000)
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        for (var month = 5; month <= 12; month++)
            repo.Transactions.Add(Row($"m{month}", $"2026-{month:00}-15", month == 5 ? may : 1000));
        repo.Transactions.Add(Row("stock", "2026-06-10", 300, ticker: "TEST3"));
        return repo;
    }

    // The same statement one month later.
    static List<StatementBlock> WithDecember()
    {
        var blocks = IfmStatementTests.Blocks();
        var last = blocks[^1];
        const decimal quote = 51.0000m;
        var pct = decimal.Round((quote / last.Quote - 1) * 100, 2);
        var yield = decimal.Round(last.Participant.Balance * (quote / last.Quote - 1), 2);
        var balance = last.Participant.Balance + 500 + yield;
        blocks.Add(new(new(2026, 12, 1), last.Profile, quote, pct, new(500, yield, balance), new(500, yield, balance),
            new(1000, 2 * yield, 2 * balance)));
        return blocks;
    }

    [Fact]
    public async Task ReplacesTheRowsInReaisKeepsWhatIsNotPublishedAndLeavesOtherAssetsAlone()
    {
        var repo = Legacy();
        var append = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("x", Pdf(), 17, false), default);
        Assert.Contains(append.Preview.Issues, i => i.Code == "legacy_rows");
        Assert.Null(append.Preview.Swap);
        Assert.Equal(17, repo.Revision);

        var result = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);

        Assert.True(result.Ok);
        Assert.Equal(8, result.Removed);
        Assert.Equal((7000m, 7000m), (result.Preview.Swap!.RemovedBrl, result.Preview.Swap.ContributedBrl));
        Assert.Equal(18, repo.Revision);
        Assert.DoesNotContain(repo.Transactions, t => t.ExternalId!.StartsWith("inv10:m", StringComparison.Ordinal));
        Assert.Equal(Row("stock", "2026-06-10", 300, ticker: "TEST3"), repo.Transactions.Single(t => t.Ticker == "TEST3"));

        // December waits for its quote at face value, on the current profile.
        var pending = repo.Transactions.Single(t => t.Quantity is not > 0 && t.Ticker != "TEST3");
        Assert.Equal(($"ifm:{result.Preview.PlanId}:2026-12:pendente", "Aporte", "2026-12-15", 1000d, result.Preview.Ticker),
            (pending.ExternalId, pending.Type, pending.Date, pending.TotalBrl, pending.Ticker));
        var plan = repo.Assets.Single(a => a.Ticker == result.Preview.Ticker);
        Assert.Equal("plan_quote", plan.Pricing!.Method);
        Assert.InRange((decimal)plan.BalanceBrl - result.Preview.BalanceBrl - 1000, -0.02m, 0.02m);

        // The copy holds exactly what left, under the operation.
        var archive = repo.Archives["a"];
        Assert.Equal($"ifm:{result.Preview.PlanId}:", archive.Prefix);
        Assert.Equal(Enumerable.Range(5, 8).Select(m => $"m{m}"), archive.Rows.Select(t => t.Id).OrderBy(id => int.Parse(id[1..])));

        // Migrating again finds nothing in reais and writes nothing.
        var again = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("b", Pdf(), 18), default, migrate: true);
        Assert.True(again.Ok);
        Assert.Null(again.Receipt);
        Assert.Equal(18, repo.Revision);
    }

    [Fact]
    public async Task ThePendingContributionGivesWayToTheOfficialRowsWhenItsMonthIsPublished()
    {
        var repo = Legacy();
        await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        var before = repo.Transactions.Count;

        // An earlier statement leaves it alone.
        var early = await new PreviewStatementHandler(repo,
            new IfmStatementTests.Reader(IfmStatementTests.Words(IfmStatementTests.Blocks())), IfmStatementTests.Sources)
            .ExecuteAsync(Uid, Pdf(), null, default);
        Assert.True(early.Writable);
        Assert.Null(early.Swap);

        var result = await UseCase(repo, WithDecember()).ExecuteAsync(Uid, Pdf(2), null, Attempt("b", Pdf(2), 18, false), default);

        Assert.True(result.Ok);
        Assert.Equal((1, 2), (result.Removed, result.Imported));
        Assert.Equal(before + 1, repo.Transactions.Count);
        Assert.DoesNotContain(repo.Transactions, t => t.ExternalId!.EndsWith(":pendente", StringComparison.Ordinal));
        Assert.Equal("2026-12", result.Preview.Through);
        var plan = repo.Assets.Single(a => a.Ticker == result.Preview.Ticker);
        Assert.InRange((decimal)plan.BalanceBrl - result.Preview.BalanceBrl, -0.02m, 0.02m);
        // Only a migration keeps a copy.
        Assert.Single(repo.Archives);
    }

    [Fact]
    public async Task RefusesWhenTheLedgerAndTheStatementAreNotTheSameMoney()
    {
        var short5 = Legacy(may: 999.90);
        var mismatch = await UseCase(short5).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        Assert.False(mismatch.Ok);
        Assert.Contains(mismatch.Preview.Issues, i => i is { Month: "2026", Code: "migration_mismatch" });
        Assert.Equal((17, 9), (short5.Revision, short5.Transactions.Count));
        Assert.Empty(short5.Archives);

        // Five cents in the year is rounding.
        var rounding = Legacy(may: 999.96);
        Assert.True((await UseCase(rounding).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true)).Ok);

        // A withdrawal in reais cannot be told apart from what the statement brings.
        var sale = Legacy();
        sale.Transactions.Add(Row("out", "2026-08-20", 50, "Venda"));
        var unsupported = await UseCase(sale).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        Assert.False(unsupported.Ok);
        Assert.Contains(unsupported.Preview.Issues, i => i.Code == "legacy_unsupported");
        Assert.Equal(17, sale.Revision);

        // The mode is part of what the attempt signs.
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            UseCase(Legacy()).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17, false), default, migrate: true));
    }

    // The last published month entered a day late, in the month after it, next to that month's own contribution.
    static PortfolioUseCasesTests.FakePortfolioRepository Late(double late = 1000, string on = "2026-12-01", double december = 700)
    {
        var repo = Legacy();
        repo.Transactions.RemoveAll(t => t.Id is "m11" or "m12");
        repo.Transactions.Add(Row("late", on, late));
        repo.Transactions.Add(Row("m12", "2026-12-15", december));
        return repo;
    }

    [Fact]
    public async Task AContributionEnteredAfterItsMonthClosesThatMonthAndIsNotCountedTwice()
    {
        var repo = Late();
        var result = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);

        Assert.True(result.Ok, string.Join(" ", result.Preview.Issues.Select(i => i.Code)));
        Assert.Equal(8, result.Removed);
        Assert.Equal((7000m, 7000m), (result.Preview.Swap!.RemovedBrl, result.Preview.Swap.ContributedBrl));
        // Only December waits for its quote. November came with the statement.
        var pending = repo.Transactions.Single(t => t.Quantity is not > 0 && t.Ticker != "TEST3");
        Assert.Equal(($"ifm:{result.Preview.PlanId}:2026-12:pendente", "2026-12-15", 700d),
            (pending.ExternalId, pending.Date, pending.TotalBrl));
        var plan = repo.Assets.Single(a => a.Ticker == result.Preview.Ticker);
        Assert.InRange((decimal)plan.BalanceBrl - result.Preview.BalanceBrl - 700, -0.02m, 0.02m);

        // Two rows of the same value: the earliest is the late one.
        var twin = Late(december: 1000);
        var both = await UseCase(twin).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        Assert.True(both.Ok);
        Assert.Equal("2026-12-15", twin.Transactions.Single(t => t.Quantity is not > 0 && t.Ticker != "TEST3").Date);
    }

    [Fact]
    public async Task ADecemberContributionEnteredInJanuaryClosesTheYearBefore()
    {
        var repo = Legacy();
        repo.Transactions.RemoveAll(t => t.Id == "m12");
        repo.Transactions.Add(Row("late", "2027-01-02", 1000));
        var result = await UseCase(repo, WithDecember()).ExecuteAsync(Uid, Pdf(2), null, Attempt("a", Pdf(2), 17), default, migrate: true);

        Assert.True(result.Ok, string.Join(" ", result.Preview.Issues.Select(i => i.Month + i.Code)));
        Assert.Equal((8000m, 8000m), (result.Preview.Swap!.RemovedBrl, result.Preview.Swap.ContributedBrl));
        Assert.Empty(result.Preview.Swap.Pending);
        Assert.DoesNotContain(repo.Transactions, t => t.Id == "late");
    }

    [Theory]
    // Another value, even split in two rows that add up to it.
    [InlineData(999.90, "2026-12-01", 700)]
    [InlineData(600, "2026-12-01", 400)]
    // Two months after: not a late entry.
    [InlineData(1000, "2027-01-02", 700)]
    public async Task ALaterRowThatDoesNotCloseTheMonthStillRefuses(double late, string on, double december)
    {
        var repo = Late(late, on, december);
        var result = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        Assert.False(result.Ok);
        Assert.Contains(result.Preview.Issues, i => i is { Month: "2026", Code: "migration_mismatch" });
        Assert.Equal(17, repo.Revision);
    }

    [Fact]
    public async Task ALateRowIsNotTakenWhenTheYearAlreadyCloses()
    {
        // Nothing is missing: both December rows keep waiting, as one pending contribution.
        var repo = Legacy();
        repo.Transactions.Add(Row("extra", "2026-12-01", 1000));
        var result = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        Assert.True(result.Ok);
        Assert.Equal(2000d, repo.Transactions.Single(t => t.Quantity is not > 0 && t.Ticker != "TEST3").TotalBrl);
    }

    [Fact]
    public async Task RevertPutsTheCopyBackAndTakesThePlanRowsOut()
    {
        var repo = Legacy();
        var original = repo.Transactions.OrderBy(t => t.Id).ToList();
        await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        var quotes = repo.PlanQuotes.Count;
        PortfolioAttempt Undo(string id, string operation, long? revision) =>
            PortfolioAttempt.Create(id, ImportStatementUseCase.RevertAction, operation, revision);

        Assert.False((await UseCase(repo).RevertAsync(Uid, "absent", Undo("r0", "absent", 18), default)).Ok);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => UseCase(repo).RevertAsync(Uid, "a", Undo("r1", "a", 17), default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => UseCase(repo).RevertAsync(Uid, "a", Undo("r2", "a", null), default));
        Assert.Equal(18, repo.Revision);

        var result = await UseCase(repo).RevertAsync(Uid, "a", Undo("r3", "a", 18), default);

        Assert.True(result.Ok);
        Assert.Equal(8, result.Restored);
        Assert.Equal(19, repo.Revision);
        Assert.Equal(original, repo.Transactions.OrderBy(t => t.Id));
        // The quotes stay and value nothing: no row is in plan units.
        Assert.Equal(quotes, repo.PlanQuotes.Count);
        Assert.NotEqual("plan_quote", repo.Assets.Single(a => a.Ticker == Old).Pricing?.Method);
        Assert.DoesNotContain(repo.Assets, a => a.Ticker.StartsWith(Old + "-", StringComparison.Ordinal) && a.BalanceBrl != 0);

        // A profile with quotes still stored and no row in plan units takes a row in reais again.
        Assert.Contains(repo.PlanQuotes, q => q.Ticker == Old + "-AGR");
        var (added, _, _) = await new AddTransactionUseCase(repo, repo, repo).ExecuteAsync(Uid,
            new("2026-12-20", "Negociação", "Compra", Old + "-AGR", Class, 1, 50, 50), default);
        Assert.True(added);
        repo.Transactions.RemoveAll(t => t.TotalBrl == 50);

        // Undone once.
        await Assert.ThrowsAsync<PortfolioConflictException>(() => UseCase(repo).RevertAsync(Uid, "a", Undo("r4", "a", 20), default));
        Assert.Equal(20, repo.Revision);

        // Nothing of the plan left to take out: the copy is not laid over a book that moved on.
        var emptied = Legacy();
        await UseCase(emptied).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default, migrate: true);
        emptied.Transactions.RemoveAll(t => t.ExternalId!.StartsWith("ifm:", StringComparison.Ordinal));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => UseCase(emptied).RevertAsync(Uid, "a", Undo("r5", "a", 18), default));
        Assert.Single(emptied.Transactions);
    }

    [Fact]
    public async Task ATickerKeptInQuotasRefusesRowsInReaisFromEveryOtherRoute()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var imported = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17, false), default);
        var ticker = imported.Preview.Ticker!;
        var count = repo.Transactions.Count;
        var reais = new AddTransactionRequest("2026-12-15", "Negociação", "Compra", ticker, Class, 1, 1000, 1000);

        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            new AddTransactionUseCase(repo, repo, repo).ExecuteAsync(Uid, reais, default));
        var (ok, error, _) = await new ImportPortfolioUseCase(repo, repo, repo).ExecuteAsync(Uid, new([reais]), default);
        Assert.False(ok);
        Assert.Contains("cotas", error);
        Assert.Equal(count, repo.Transactions.Count);
        Assert.Equal("plan_quote", repo.Assets.Single(a => a.Ticker == ticker).Pricing!.Method);

        var book = (await repo.ReadCompleteAsync(Uid, default)).RequireComplete(Uid);
        PortfolioTransaction Entry(string symbol, double? quantity, double? price, string date = "2026-11-30") =>
            new("n", Uid, date, "Fluxo externo", "Aporte", symbol, Class, quantity, price, 100, 0, "Confirmado", "");
        var quote = (double)book.PlanQuotes.Single(q => q.Ticker == ticker && q.Day == new DateOnly(2026, 11, 30)).Quote;
        Assert.Null(PlanQuoteBook.Refused(book, [Entry(ticker, 2, quote), Entry("TEST3", 1, 100), Entry("PREV-OUTRO", null, null)]));
        Assert.Equal(ticker, PlanQuoteBook.Refused(book, [Entry(ticker, 2, quote + 0.001)]));
        Assert.Equal(ticker, PlanQuoteBook.Refused(book, [Entry(ticker.ToLowerInvariant(), 2, quote, "2026-11-29")]));
        Assert.Equal(ticker, PlanQuoteBook.Refused(book, [Entry(ticker, null, null)]));
    }
}
