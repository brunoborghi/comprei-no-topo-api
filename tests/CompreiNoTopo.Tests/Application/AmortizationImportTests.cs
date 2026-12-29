using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

// Every way into the ledger takes principal paid back under the same rule.
public class AmortizationImportTests
{
    const string Uid = "u";

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    }

    static AddTransactionRequest Buy(string ticker = "DEB-X", string? product = "p") =>
        new("2026-01-05", null, "Compra", ticker, "Renda Fixa", 1, 1000, 1000, CustomProductId: product, YieldCurve: new("prefixado", 12));
    static AddTransactionRequest Amortize(string ticker = "DEB-X", string cls = "Renda Fixa", double total = 200) =>
        new("2026-06-15", null, "Amortização", ticker, cls, null, null, total);

    static PortfolioUseCasesTests.FakePortfolioRepository Book(string? payments = "amortizacao", bool held = false)
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        repo.Products.Add(new("p", Uid, "DEB-X", "Debênture X", "Debênture", "Emissor", "prefixado", 12, Payments: payments));
        if (held) repo.Transactions.Add(new("t", Uid, "2026-01-05", "Negociação", "Compra", "DEB-X", "Renda Fixa", 1, 1000, 1000, 0,
            "Confirmado", "", "p", new("prefixado", 12)));
        return repo;
    }

    // Null when the rows were taken, or the reason they were not.
    static async Task<string?> File(PortfolioUseCasesTests.FakePortfolioRepository repo, params AddTransactionRequest[] rows)
    {
        var (ok, error, _) = await new ImportPortfolioUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, new([.. rows]), default);
        return ok ? null : error;
    }

    static async Task<string?> Batch(PortfolioUseCasesTests.FakePortfolioRepository repo, params AddTransactionRequest[] rows)
    {
        try
        {
            await new ImportBatchUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, "batch",
                new(1, rows.Length, 0, repo.Revision, [.. rows.Select((r, i) => new ImportLine(i + 1, "include", r))]), default);
            return null;
        }
        catch (PortfolioConflictException e) { return e.Message; }
    }

    static async Task<string?> Single(PortfolioUseCasesTests.FakePortfolioRepository repo, params AddTransactionRequest[] rows)
    {
        try
        {
            foreach (var row in rows)
                await new AddTransactionUseCase(repo, repo, repo, clock: new Clock()).ExecuteAsync(Uid, row, default);
            return null;
        }
        catch (PortfolioConflictException e) { return e.Message; }
    }

    public static TheoryData<string> Ways => ["file", "batch", "single"];
    static Task<string?> Send(string way, PortfolioUseCasesTests.FakePortfolioRepository repo, params AddTransactionRequest[] rows) =>
        way == "file" ? File(repo, rows) : way == "batch" ? Batch(repo, rows) : Single(repo, rows);

    [Theory, MemberData(nameof(Ways))]
    public async Task PrincipalPaidBackEntersOnAPositionWhoseContractAmortizes(string way)
    {
        var repo = Book(held: true);
        Assert.Null(await Send(way, repo, Amortize()));
        Assert.Equal(800, Assert.Single(repo.Assets).InvestedBrl);
        Assert.Equal("Evento corporativo", repo.Transactions[^1].Group);

        // The purchase may come in the same file, in any order.
        repo = Book();
        Assert.Null(await Send(way, repo, Buy(), Amortize()));
        Assert.Equal(800, Assert.Single(repo.Assets).InvestedBrl);
        if (way == "single") return;
        repo = Book();
        Assert.Null(await Send(way, repo, Amortize(), Buy()));
        Assert.Equal(800, Assert.Single(repo.Assets).InvestedBrl);
    }

    [Theory, MemberData(nameof(Ways))]
    public async Task EverythingElseIsRefusedAndNothingIsWritten(string way)
    {
        async Task Refused(PortfolioUseCasesTests.FakePortfolioRepository repo, params AddTransactionRequest[] rows)
        {
            var before = repo.Transactions.Count;
            Assert.Contains("Amortização exige", await Send(way, repo, rows));
            Assert.Equal(before, repo.Transactions.Count);
        }
        // No position, and rows of principal that would only vouch for each other.
        await Refused(Book(), Amortize());
        if (way != "single") await Refused(Book(), Amortize(), Amortize(total: 100));
        // Naming the contract does not make a position either.
        await Refused(Book(), Amortize() with { CustomProductId = "p" });
        // A contract that does not amortize, or that belongs to someone else.
        foreach (var payments in new[] { null, "bullet", "juros_periodicos" })
            await Refused(Book(payments, held: true), Amortize());
        await Refused(Book(held: true), Amortize(cls: "FIIs"));
        await Refused(Book(held: true), Amortize("OUTRO"));
        // A cancelled purchase is not a position.
        var cancelled = Book(held: true);
        cancelled.Transactions[0] = cancelled.Transactions[0] with { Status = "Cancelado" };
        await Refused(cancelled, Amortize());
    }

    [Fact]
    public async Task TheRefusalSaysWhichLineIsWrong()
    {
        Assert.Contains("#2", await File(Book("bullet"), Buy(), Amortize()));
        Assert.Contains("Linha 2", await Batch(Book("bullet"), Buy(), Amortize()));
    }

    [Fact]
    public async Task AFileSentAgainDoesNotPayThePrincipalTwice()
    {
        var repo = Book();
        Assert.Null(await File(repo, Buy(), Amortize()));
        Assert.Null(await File(repo, Buy(), Amortize()));
        Assert.Equal(2, repo.Transactions.Count);
        Assert.Contains("duplicidade", await Batch(repo, Amortize()));
    }
}
