using System.Security.Cryptography;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Infrastructure;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

/// Recording a trade keeps the income that the reconcile found in the market events already collected.
public sealed class CollectedIncomeTests
{
    const string Uid = "u";

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 6, 10, 15, 0, 0, TimeSpan.Zero);
    }

    // The reconcile reads the same history the collection stored.
    sealed class Feed(InMemorySharedMarketRepository market) : OfflineQuoteProvider
    {
        public override async Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(
            IReadOnlyList<string> tickers, CancellationToken ct)
        {
            var events = new Dictionary<string, List<ServerCorporateEvent>>();
            foreach (var ticker in tickers)
                if (await market.ReadDividendBaseAsync(ticker, ct) is { } stored) events[ticker] = [.. stored.Events];
            return events;
        }
    }

    static PortfolioTransaction Buy(string ticker) => new("buy-" + ticker, Uid, "2025-01-10", "Negociação", "Compra", ticker,
        "Ações BR", 10, 10, 100, 0, "Confirmado", "");

    static ServerCorporateEvent Event(string ticker, string ex, string? pay, double amount, string kind = "dividend") =>
        new($"{ticker}-{ex}", ticker, kind, ex, pay, amount, null, null, null, "BRL", "b3", "Provento", RecordDate: DateOnly.Parse(ex));

    static readonly AddTransactionRequest Purchase = new("2026-06-01", null, "Compra", "NEWW3", "Ações BR", 1, 5, 5);

    sealed class Scenario
    {
        public PortfolioUseCasesTests.FakePortfolioRepository Repo { get; } = new();
        public InMemorySharedMarketRepository Market { get; } = new();
        public PortfolioReleases Releases { get; init; } = PortfolioReleases.Empty;
        public IMarketEvidenceReader Evidence => new MarketEvidenceReader(Market, null!, Releases);

        public async Task<string> Reconciled()
        {
            Repo.Transactions.AddRange([Buy("AAAA3"), Buy("BBBB3")]);
            await Market.SaveCachedCorporateEventsAsync("AAAA3",
                [Event("AAAA3", "2026-04-01", "2026-04-20", 1), Event("AAAA3", "2026-06-02", "2026-07-15", 0.5, "jcp")], default);
            await Market.SaveCachedCorporateEventsAsync("BBBB3",
                [Event("BBBB3", "2026-05-04", "2026-05-20", 0.3), Event("BBBB3", "2026-06-03", "2026-08-10", 0.2)], default);
            await new ReconcilePortfolioUseCase(Repo, Repo, Repo, liveQuoteProvider: new Feed(Market), clock: new Clock(),
                releases: Releases).ExecuteAsync(Uid, default);
            Assert.Equal(2, Repo.Summary!.DividendsSummary!.Entries.Count(e => e.Status == "A Receber"));
            return Income();
        }

        public string Income() => JsonSerializer.Serialize(new
        {
            Summary = Repo.Summary!.DividendsSummary! with { IncomeBook = null },
            Repo.Summary.DividendsSummary.IncomeBook!.Rights,
            Assets = Repo.Assets.Where(a => a.Ticker != "NEWW3").OrderBy(a => a.Ticker).Select(a => (a.Ticker, a.TotalDividendsBrl).ToString())
        });

        public async Task<string> Add()
        {
            var (ok, error, data) = await new AddTransactionUseCase(Repo, Repo, Repo, clock: new Clock(), releases: Releases, evidence: Evidence)
                .ExecuteAsync(Uid, Purchase, default);
            Assert.True(ok, error);
            return data!.Transaction.Id;
        }

        public Task Delete(string id) => new DeleteTransactionUseCase(Repo, Repo, Repo, clock: new Clock(), releases: Releases, evidence: Evidence)
            .ExecuteAsync(Uid, id, default);
    }

    [Fact]
    public async Task AddingAndDeletingAPurchaseKeepsTheIncomeOfTheOtherAssets()
    {
        var book = new Scenario();
        var before = await book.Reconciled();
        var id = await book.Add();
        Assert.Equal(before, book.Income());
        await book.Delete(id);
        Assert.Equal(before, book.Income());
    }

    [Fact]
    public async Task EditingImportingAndRepricingKeepItToo()
    {
        var book = new Scenario();
        // A contract to reprice, and a row of another asset to correct.
        book.Repo.Transactions.Add(Buy("CDB-TESTE") with { AssetClass = "Renda Fixa", Quantity = 1, UnitPrice = 100 });
        var before = await book.Reconciled();
        var repo = book.Repo;

        var id = await book.Add();
        var change = new EditTransactionRequest("2026-06-02", "Compra", 2, 5, 10, 0, "");
        var attempt = PortfolioAttempt.Create("k", EditTransactionUseCase.Action, EditTransactionUseCase.Intent(id, change), repo.Revision);
        var edited = await new EditTransactionUseCase(repo, repo, repo, clock: new Clock(), releases: book.Releases, evidence: book.Evidence)
            .ExecuteAsync(Uid, id, change, attempt, default);
        Assert.True(edited.Found && edited.Error == null, edited.Error);
        Assert.Equal(before, book.Income());

        var imported = await new ImportPortfolioUseCase(repo, repo, repo, clock: new Clock(), releases: book.Releases, evidence: book.Evidence)
            .ExecuteAsync(Uid, new([Purchase with { Date = "2026-06-03" }]), default);
        Assert.True(imported.Ok, imported.Error);
        Assert.Equal(before, book.Income());

        var priced = await new UpdateAssetValuationUseCase(repo, repo, repo, clock: new Clock(), releases: book.Releases, evidence: book.Evidence)
            .ExecuteAsync(Uid, "CDB-TESTE", new(120), default);
        Assert.True(priced.Ok, priced.Error);
        Assert.Equal(before, book.Income());
    }

    [Fact]
    public async Task AnEventOlderThanTheReconcileReadsStaysOut()
    {
        var book = new Scenario();
        book.Repo.Transactions.Add(Buy("AAAA3") with { Id = "old", Date = "2015-01-05" });
        await book.Market.SaveCachedCorporateEventsAsync("AAAA3",
            [Event("AAAA3", "2016-06-09", "2016-06-20", 7), Event("AAAA3", "2016-06-10", "2016-06-21", 1)], default);
        await book.Add();
        Assert.Equal("2016-06-10", Assert.Single(book.Repo.Summary!.DividendsSummary!.Entries).ExDate);
    }

    [Fact]
    public async Task OnlyTheMonthTheArchiveAddedToTheSourceKeepsTheWarning()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string Store(byte[] bytes, string suffix)
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                File.WriteAllBytes(Path.Combine(dir.FullName, hash + suffix), bytes);
                return hash;
            }
            Disclosure Row(DateOnly record, DateOnly pay, double rate) =>
                new("AAAA3", record, pay, rate, false, "cvm-ipe", $"{record:yyyyMMdd}", 1, new string('a', 64));
            // The first is the event the source already has. Only the archive knows the second.
            var dividends = Store(JsonSerializer.SerializeToUtf8Bytes(new[]
                { Row(new(2026, 4, 1), new(2026, 4, 20), 1), Row(new(2025, 3, 3), new(2025, 3, 20), 0.4) }), ".json");
            var csv = new System.Text.StringBuilder("date,ticker,close\n");
            for (var day = new DateOnly(2025, 1, 10); day <= new DateOnly(2026, 6, 10); day = day.AddDays(1))
                if (CompreiNoTopo.Domain.Services.FixedIncomeYieldEngine.IsBusinessDay(day))
                    csv.Append($"{day:yyyy-MM-dd},AAAA3,10\n{day:yyyy-MM-dd},BBBB3,10\n");
            var daily = Store(System.Text.Encoding.UTF8.GetBytes(csv.ToString()), ".csv");
            var book = new Scenario
            {
                Releases = new(TestReleaseFiles.Source(new()
                { ["DIVIDEND_ARCHIVE_DIR"] = dir.FullName, ["DIVIDEND_ARCHIVE_SHA256"] = dividends, ["DAILY_BRL_SHA256"] = daily }))
            };
            // The month in course also has the asset just recorded, whose income nobody collected.
            string[] Warned() => [.. book.Repo.Summary!.Returns!.DailyTwr!.Months.Where(m => m.Month != "2026-06" &&
                m.Estimates.ContainsKey("known_payments_only")).Select(m => m.Month)];

            await book.Reconciled();
            Assert.Equal(["2025-03"], Warned());
            await book.Add();
            Assert.Equal(["2025-03"], Warned());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task TheDividendReleaseDoesNotReplaceTheEventsCollectedAfterIt()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            // Older than every collected event, as a fixed release is.
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { new Disclosure("AAAA3", new(2025, 3, 3), new(2025, 3, 20), 0.4, false,
                "ri", "old", 1, new string('a', 64)) });
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            await File.WriteAllBytesAsync(Path.Combine(dir.FullName, hash + ".json"), bytes);
            var book = new Scenario { Releases = new(TestReleaseFiles.Source(new() { ["DIVIDEND_ARCHIVE_DIR"] = dir.FullName, ["DIVIDEND_ARCHIVE_SHA256"] = hash })) };
            var before = await book.Reconciled();
            Assert.Contains("\"old#1\"", before);
            var id = await book.Add();
            Assert.Equal(before, book.Income());
            await book.Delete(id);
            Assert.Equal(before, book.Income());
        }
        finally { dir.Delete(true); }
    }
}
