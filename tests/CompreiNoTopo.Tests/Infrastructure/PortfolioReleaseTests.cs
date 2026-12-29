using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PortfolioReleaseTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private readonly DateOnly through = new(2026, 1, 31);
    private readonly Dictionary<string, string?> settings = new();
    public void Dispose() => root.Delete(true);

    private string Store(string name, object data)
    {
        var bytes = data is string text ? Encoding.UTF8.GetBytes(text) : JsonSerializer.SerializeToUtf8Bytes(data);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        File.WriteAllBytes(Path.Combine(root.FullName, hash + (data is string ? ".csv" : ".json")), bytes);
        settings["DIVIDEND_ARCHIVE_DIR"] = root.FullName;
        settings[name] = hash;
        return hash;
    }

    private PortfolioReleases Load() => new(TestReleaseFiles.Source(settings));

    private string Seed()
    {
        var hash = Store("DIVIDEND_ARCHIVE_SHA256", new[] {
            new Disclosure("TEST3", through, through, 2, false, "ri", "event", 1, new string('b',64)) });
        var instruments = Store("INSTRUMENT_ARCHIVE_SHA256", new InstrumentRelease(hash, through, [], [], [], [], []));
        var month = Store("RETURN_MONTH_SHA256", new MonthlyRelease(instruments, through, []));
        Store("RETURN_EQUITY_SHA256", new EquityRelease(month, [
            new("TEST3", "BRTEST000001", "2026-01", [new("2026-01-10", "2026-01-23", 2m, "id", "JCP")],
                13, "20260130")], []));
        Store("RETURN_PRICE_SHA256", new ReturnPriceRelease(instruments, through, [new("ABC", through, 9, "daily")]));
        Store("DAILY_BRL_SHA256", "date,ticker,close\n2026-01-30,TEST3,13.55\n");
        return hash;
    }

    [Fact]
    public void LoadsAndPinsASeparateSetPerHost()
    {
        var hash = Seed();
        var first = Load();
        settings.Clear();
        var empty = Load();
        Assert.Equal(hash, first.Versions.Dividends);
        Assert.True(first.Applies("test3"));
        Assert.False(empty.Applies("TEST3"));
        Assert.Equal(through, first.Archive!.Through);
        var market = first.Prices(new());
        Assert.Equal(13.55m, market.DailyBrlPrices![("TEST3", through.AddDays(-1))]);
        Assert.Equal(9, market.SupplementalUsdCloses![("ABC", "2026-01")]);
        Assert.Equal(13, market.EstimatedMonths![("TEST3", "2026-01")].Close);
        Assert.Null(empty.Prices(new()).DailyBrlPrices);
        Assert.Null(empty.Archive);
        File.Delete(Path.Combine(root.FullName, hash + ".json"));
        Assert.True(first.Applies("TEST3"));
    }

    [Theory]
    [InlineData("RETURN_EQUITY_SHA256")]
    [InlineData("RETURN_MONTH_SHA256")]
    [InlineData("RETURN_PRICE_SHA256")]
    [InlineData("INSTRUMENT_ARCHIVE_SHA256")]
    public void ChangedBytesNeverBecomeAnAbsentSource(string key)
    {
        Seed();
        File.AppendAllText(Path.Combine(root.FullName, settings[key] + ".json"), " ");
        Assert.Throws<InvalidDataException>(() => Load().Prices(new()));
    }

    [Fact]
    public void RequiresMatchingParentAndCutoff()
    {
        Seed();
        Store("RETURN_EQUITY_SHA256", new EquityRelease(new string('a', 64), [], []));
        Assert.Throws<InvalidDataException>(() => Load().Prices(new()));
        settings.Remove("RETURN_EQUITY_SHA256");
        Store("RETURN_MONTH_SHA256", new MonthlyRelease(settings["INSTRUMENT_ARCHIVE_SHA256"]!, through.AddDays(-1), []));
        Assert.Throws<InvalidDataException>(() => Load().Prices(new()));
        settings.Remove("DIVIDEND_ARCHIVE_SHA256");
        Assert.Throws<InvalidDataException>(() => Load().Archive);
    }

    [Fact]
    public void PaymentSourcesReachTheIncomeBook()
    {
        var hash = Seed();
        DateOnly ex = new(2025, 11, 10), pay = new(2025, 12, 5);
        Store("INSTRUMENT_ARCHIVE_SHA256", new InstrumentRelease(hash, through, [], [], [],
            [new("p1", new string('c', 64), "FUND11", "BRTEST000002", "issuer", "Amortizacao", ex, pay, 1),
             new("p2", new string('c', 64), "FUND11", "BRTEST000002", "issuer", "Rendimento", ex, pay, 2)],
            [new("ABC", ex, pay, 1, ["doc"]), new("OTHER", ex, pay, 1, ["doc"])]));
        foreach (var key in new[] { "RETURN_MONTH_SHA256", "RETURN_EQUITY_SHA256", "RETURN_PRICE_SHA256" }) settings.Remove(key);
        var buy = new CompreiNoTopo.Domain.Entities.PortfolioTransaction("1", "A", "2025-01-02", "Negociação", "Compra", "ABC",
            "Stocks EUA", 10, 10, 100, 0, "Confirmado", "", "USD", ExternalId: "inv10:1");
        // The identity of the fund is not confirmed on that day, and an amortization is never income.
        var fund = buy with { Id = "2", Ticker = "FUND11", AssetClass = "FIIs", Currency = "BRL", ExternalId = "inv10:2" };
        CompreiNoTopo.Domain.Entities.PortfolioTransaction[] rows = [buy, fund];
        var personal = JsonSerializer.SerializeToUtf8Bytes(new
        {
            owner = "A",
            from = "2025-01-01",
            through = "2026-01-31",
            transactionDigest = TwrPrivateRelease.Digest(rows),
            balances = new[] { new { symbol = "RDB-X", day = "2026-01-31", balance = 1 } },
            payments = new[] { new { id = "a", day = "2025-12-05", symbol = "ABC", netBrl = 35 } },
            instrumentDigests = new Dictionary<string, string> { ["ABC"] = TwrPrivateRelease.Digest([buy]) }
        });
        settings["TWR_PRIVATE_SHA256"] = Convert.ToHexStringLower(SHA256.HashData(personal));
        settings["TWR_PRIVATE_DIR"] = Directory.CreateDirectory(Path.Combine(root.FullName, "private")).FullName;
        File.WriteAllBytes(Path.Combine(settings["TWR_PRIVATE_DIR"]!, settings["TWR_PRIVATE_SHA256"] + ".json"), personal);
        var releases = Load();
        // The reconcile and the paged income read get the same two sources.
        foreach (var market in new[] { releases.Attach(rows, new()), releases.PaymentSources(rows, new()) })
        {
            Assert.Equal(new PaymentEvidence("ABC", ex, pay, 1, "USD"), Assert.Single(market.PaymentEvidence!));
            Assert.Equal("ABC", Assert.Single(market.InvestorPayments!.Entries).Ticker);
            // A changed ledger no longer matches the digest. The public document still stands.
            var changed = releases.PaymentSources([buy with { Quantity = 11 }, fund], new());
            Assert.Null(changed.InvestorPayments);
            Assert.Single(changed.PaymentEvidence!);
        }
        Assert.Null(PortfolioReleases.Empty.PaymentSources(rows, new()).PaymentEvidence);
    }

    [Fact]
    public void PrivateInputsNeverFallBackToSharedFiles()
    {
        var hash = Seed();
        settings["TWR_PRIVATE_SHA256"] = hash;
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Source(settings).ReadPrivate());
        settings["TWR_PRIVATE_DIR"] = "relative";
        Assert.Throws<InvalidDataException>(() => TestReleaseFiles.Source(settings).ReadPrivate());
        settings["DIVIDEND_ARCHIVE_SHA256"] = "../not-a-release";
        Assert.Throws<InvalidDataException>(() => Load().Applies("TEST3"));
    }

    [Fact]
    public async Task DividendVersionProtectsReadsAndTaxReport()
    {
        var hash = Seed();
        var selected = Load();
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var book = await repo.ReadCompleteAsync("A", default);
        var basis = book with
        {
            ConsolidatedSummary =
            PortfolioConsolidationEngine.BuildConsolidatedSummary(TestConsolidation.Time, [], []) with { DividendRelease = hash }
        };
        Assert.Same(basis, basis.RequireCurrent(selected));
        Assert.Throws<PortfolioConflictException>(() => basis.RequireCurrent(PortfolioReleases.Empty));
        Assert.Equal(2025, TaxReport.Build(basis, "A", 2025, new(2026, 1, 31), releases: selected).Year);
        Assert.Throws<PortfolioConflictException>(() => TaxReport.Build(basis, "A", 2025, new(2026, 1, 31)));
    }
}
