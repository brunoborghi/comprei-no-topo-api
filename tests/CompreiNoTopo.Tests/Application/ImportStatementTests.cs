using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public class ImportStatementTests
{
    const string Uid = "owner";
    static MemoryStream Pdf(byte marker = 1) => new([37, 80, 68, 70, 45, marker]);

    static ImportStatementUseCase UseCase(PortfolioUseCasesTests.FakePortfolioRepository repo, decimal contribution = 500) =>
        new(repo, repo, repo, new IfmStatementTests.Reader(IfmStatementTests.Words(IfmStatementTests.Blocks(contribution))), IfmStatementTests.Sources);

    static PortfolioAttempt Attempt(string id, MemoryStream pdf, long? revision) =>
        PortfolioAttempt.Create(id, ImportStatementUseCase.Action, ImportStatementUseCase.Intent(null, pdf), revision);

    [Fact]
    public async Task RecordsRowsAndQuotesInOneRevisionAndValuesThePlanByTheQuote()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var result = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default);

        Assert.True(result.Ok);
        Assert.Equal(result.Preview.Rows.Count, result.Imported);
        Assert.Equal(result.Preview.Quotes.Count, result.Quotes);
        Assert.Equal(18, repo.Revision);
        Assert.Equal(18, result.Receipt!.Revision);
        Assert.StartsWith("ifm:", result.Receipt.TransactionId);
        Assert.Equal(result.Imported, repo.Transactions.Count);
        Assert.Equal(result.Quotes, repo.PlanQuotes.Count);
        Assert.All(repo.PlanQuotes, q => Assert.Equal(Uid, q.OwnerId));
        var asset = repo.Assets.Single(a => a.Ticker == result.Preview.Ticker);
        Assert.Equal("plan_quote", asset.Pricing!.Method);
        Assert.InRange((decimal)asset.BalanceBrl - result.Preview.BalanceBrl, -0.02m, 0.02m);

        // A lost response is answered by the receipt. The same key with another file is refused.
        await Assert.ThrowsAsync<OperationReplayException>(() =>
            UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            UseCase(repo).ExecuteAsync(Uid, Pdf(2), null, Attempt("a", Pdf(2), 17), default));
        Assert.Equal(18, repo.Revision);

        // The same statement again has nothing new and publishes nothing.
        var again = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("b", Pdf(), 18), default);
        Assert.True(again.Ok);
        Assert.Equal((0, 0), (again.Imported, again.Quotes));
        Assert.Null(again.Receipt);
        Assert.Equal(18, repo.Revision);
    }

    [Fact]
    public async Task RefusesAStaleRevisionAnUnversionedAttemptAndAnAttemptForAnotherFile()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 16), default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("b", Pdf(), null), default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            UseCase(repo).ExecuteAsync(Uid, Pdf(2), null, Attempt("c", Pdf(), 17), default));
        Assert.Empty(repo.Transactions);
        Assert.Empty(repo.PlanQuotes);
        Assert.Equal(17, repo.Revision);
    }

    [Fact]
    public async Task WritesNothingWhenTheStatementDoesNotReconcileWithTheBook()
    {
        // Rows in reais wait for the migration.
        var legacy = new PortfolioUseCasesTests.FakePortfolioRepository();
        legacy.Transactions.Add(new("old", Uid, "2026-05-15", "Negociação", "Compra", "PREV-IFM-B3", "Previdência / Outros",
            1, 1000, 1000, 0, "Confirmado", "", ExternalId: "inv10:1"));
        var refused = await UseCase(legacy).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default);
        Assert.False(refused.Ok);
        Assert.Contains(refused.Preview.Issues, i => i.Code == "legacy_rows");
        Assert.Single(legacy.Transactions);
        Assert.Equal(17, legacy.Revision);

        // A stored quote with another value is not overwritten.
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var first = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default);
        var kept = repo.PlanQuotes[0];
        repo.PlanQuotes[0] = kept with { Quote = kept.Quote + 0.0001m };
        var conflict = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("b", Pdf(), 18), default);
        Assert.False(conflict.Ok);
        Assert.Contains(conflict.Preview.Issues, i => i.Code == "quote_conflict");
        Assert.Equal(18, repo.Revision);
        Assert.Equal(first.Imported, repo.Transactions.Count);

        var preview = await new PreviewStatementHandler(repo,
            new IfmStatementTests.Reader(IfmStatementTests.Words(IfmStatementTests.Blocks())), IfmStatementTests.Sources).ExecuteAsync(Uid, Pdf(), null, default);
        Assert.Contains(preview.Issues, i => i.Code == "quote_conflict");
    }

    // Another issuer needs only its own reader. Routes, reconciliation and storage are shared.
    sealed class OtherSource : IStatementSource
    {
        public PlanSource Plan { get; } = new("other", "Previdência / Outros", new Dictionary<string, string>
        {
            ["B3 Agressivo"] = "PREV-OTHER-A",
            ["B3 Conservador"] = "PREV-OTHER-C"
        });
        public bool Reads;
        public PlanStatement Parse(IReadOnlyList<StatementWord> words) =>
            Reads ? new("77", null, IfmStatementTests.Blocks(), 0) : new(null, null, [], 0);
    }

    [Fact]
    public async Task AnyIssuerGoesThroughTheSameRouteAndKeepsItsOwnTickersAndIdentifiers()
    {
        var other = new OtherSource { Reads = true };
        var sources = new StatementSources([other, new IfmStatementSource()]);
        var reader = new IfmStatementTests.Reader([]);
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var useCase = new ImportStatementUseCase(repo, repo, repo, reader, sources);
        PortfolioAttempt Attempt(string id, string? source, long revision) =>
            PortfolioAttempt.Create(id, ImportStatementUseCase.Action, ImportStatementUseCase.Intent(source, Pdf()), revision);

        // Detected from the file: the first layout that reads a plan out of it.
        var result = await useCase.ExecuteAsync(Uid, Pdf(), null, Attempt("a", null, 17), default);
        Assert.True(result.Ok);
        Assert.Equal(("other", "77", "PREV-OTHER-C"), (result.Preview.Source, result.Preview.PlanId, result.Preview.Ticker));
        Assert.StartsWith("other:77:", result.Receipt!.TransactionId);
        Assert.All(repo.Transactions, t => Assert.StartsWith("other:77:", t.ExternalId));
        Assert.All(repo.Transactions, t => Assert.StartsWith("PREV-OTHER-", t.Ticker));
        Assert.Equal("plan_quote", repo.Assets.Single(a => a.Ticker == "PREV-OTHER-C").Pricing!.Method);

        // Named: only that layout is tried, and the name is part of what the attempt signs.
        var named = await new PreviewStatementHandler(repo, reader, sources).ExecuteAsync(Uid, Pdf(), "ifm", default);
        Assert.Equal("ifm", named.Source);
        Assert.Contains(named.Issues, i => i.Code == "unrecognized_layout");
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            useCase.ExecuteAsync(Uid, Pdf(), "other", Attempt("b", null, 18), default));
        Assert.True(sources.Knows("other") && sources.Knows("ifm") && !sources.Knows("x"));

        // No layout reads the file.
        other.Reads = false;
        var unknown = await new PreviewStatementHandler(repo, reader, sources).ExecuteAsync(Uid, Pdf(), null, default);
        Assert.Equal("", unknown.Source);
        Assert.False(unknown.Writable);
    }

    // The export carries the quotes. An import of that file carries only rows: the statement brings the quotes back.
    [Fact]
    public async Task AnExportedBookImportedElsewhereGetsItsQuotesBackFromTheStatement()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var first = await UseCase(repo).ExecuteAsync(Uid, Pdf(), null, Attempt("a", Pdf(), 17), default);
        var plan = repo.Assets.Single(a => a.Ticker == first.Preview.Ticker);

        var export = await new ExportPortfolioUseCase(repo).ExecuteAsync(Uid, "json", default);
        using var json = System.Text.Json.JsonDocument.Parse(export.Content);
        var quotes = json.RootElement.GetProperty("planQuotes");
        Assert.Equal(first.Quotes, quotes.GetArrayLength());
        Assert.Equal(repo.PlanQuotes.Select(q => (q.Ticker, q.Day.ToString("yyyy-MM-dd"), q.Quote)).Order(),
            quotes.EnumerateArray().Select(q => (q.GetProperty("ticker").GetString()!, q.GetProperty("day").GetString()!,
                q.GetProperty("quote").GetDecimal())).Order());

        var rows = System.Text.Json.JsonSerializer.Deserialize<List<CompreiNoTopo.Application.DTOs.AddTransactionRequest>>(
            json.RootElement.GetProperty("transactions").GetRawText(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var other = new PortfolioUseCasesTests.FakePortfolioRepository();
        Assert.True((await new ImportPortfolioUseCase(other, other, other).ExecuteAsync(Uid, new(rows), default)).Ok);
        Assert.Equal(first.Imported, other.Transactions.Count);
        Assert.Empty(other.PlanQuotes);
        Assert.NotEqual("plan_quote", other.Assets.Single(a => a.Ticker == plan.Ticker).Pricing?.Method);

        // A book without a plan is exported exactly as before.
        var plain = await new ExportPortfolioUseCase(other).ExecuteAsync(Uid, "json", default);
        Assert.DoesNotContain("planQuotes", plain.Content);

        var again = await UseCase(other).ExecuteAsync(Uid, Pdf(), null, Attempt("b", Pdf(), other.Revision), default);
        Assert.True(again.Ok, string.Join("; ", again.Preview.Issues.Select(i => i.Code)));
        Assert.Equal((0, first.Quotes), (again.Imported, again.Quotes));
        var back = other.Assets.Single(a => a.Ticker == plan.Ticker);
        Assert.Equal(("plan_quote", plan.Quantity, plan.BalanceBrl), (back.Pricing!.Method, back.Quantity, back.BalanceBrl));
    }
}
