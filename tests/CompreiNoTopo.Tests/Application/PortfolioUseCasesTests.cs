using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class PortfolioUseCasesTests
{
    [Fact]
    public async Task ResetPortfolio_RejectsWhenConfirmPhraseDoesNotMatchZerar()
    {
        var repo = new FakePortfolioRepository();
        var useCase = new ResetPortfolioUseCase(repo, repo);

        var (ok, error, data) = await useCase.ExecuteAsync("uid-1", new ResetPortfolioRequest("apagar"), CancellationToken.None);

        Assert.False(ok);
        Assert.NotNull(error);
        Assert.Null(data);
        Assert.False(repo.ResetCalled);
    }

    [Fact]
    public async Task ResetPortfolio_CapturesBackupAndClearsCollectionsWhenConfirmed()
    {
        var repo = new FakePortfolioRepository();
        repo.Transactions.Add(new PortfolioTransaction("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "ITUB4", "Ações BR", 10, 30, 300, 0, "Confirmado", ""));
        var useCase = new ResetPortfolioUseCase(repo, repo);

        await Assert.ThrowsAsync<PortfolioConflictException>(() => useCase.ExecuteAsync("uid-1", new("ZERAR"), default));
        var preview = (await repo.ReadCompleteAsync("uid-1", default)).Coverage!;
        var (ok, error, data) = await useCase.ExecuteAsync("uid-1", new("ZERAR"), default, preview.ResetPreview, preview.Revision);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(data);
        Assert.True(data!.Cleared);
        Assert.Single(data.Backup.Transactions);
        Assert.True(repo.ResetCalled);
        Assert.Empty(repo.Transactions);
    }

    private sealed class MidnightClock : TimeProvider
    {
        public int Reads { get; private set; }
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 2, 1, 2, 59, 59, TimeSpan.Zero).AddSeconds(Reads++);
    }

    [Fact]
    public async Task ImportUsesOneInstantAcrossSaoPauloMidnight()
    {
        var clock = new MidnightClock();
        var repo = new FakePortfolioRepository();
        var import = new ImportPortfolioUseCase(repo, repo, repo, clock: clock);
        var request = new ImportPortfolioRequest(
            [new AddTransactionRequest("2026-01-10", "Negociação", "Compra", "PETR4", "Ações BR", 10, 38, 380)]);
        var (ok, error, _) = await import.ExecuteAsync("uid-1", request, default);
        Assert.True(ok, error);
        Assert.Equal(1, clock.Reads);
        Assert.Equal("2026-02-01T02:59:59.0000000+00:00", repo.Summary!.UpdatedAt);
        Assert.Equal(repo.Summary.UpdatedAt, Assert.Single(repo.Assets).UpdatedAt);
        Assert.Equal("2026-01-31", repo.Summary.Returns!.Through);
    }

    [Fact]
    public async Task ImportPortfolio_SkipsDuplicatesAndConsolidatesAssets()
    {
        var repo = new FakePortfolioRepository();
        repo.Transactions.Add(new PortfolioTransaction("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "PETR4", "Ações BR", 10, 38, 380, 0, "Confirmado", ""));
        var useCase = new ImportPortfolioUseCase(repo, repo, repo);

        var req = new ImportPortfolioRequest(
        [
            new AddTransactionRequest("2026-01-10", "Negociação", "Compra", "PETR4", "Ações BR", 10, 38, 380),
            new AddTransactionRequest("2026-01-15", "Negociação", "Compra", "PETR4", "Ações BR", 20, 41, 820)
        ]);

        var (ok, error, data) = await useCase.ExecuteAsync("uid-1", req, CancellationToken.None);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(1, data!.ImportedCount);
        Assert.Equal(1, data.SkippedDuplicatesCount);
        Assert.Equal(1, data.ConsolidatedAssetsCount);
        var petr = Assert.Single(repo.Assets);
        Assert.Equal(30, petr.Quantity);
        Assert.Equal(40.0, petr.AvgPrice, precision: 2);
    }

    [Fact]
    public async Task ImportPortfolio_AcceptsUpTo1000ItemsNormalizesAliasesAndSupportsSplits()
    {
        var repo = new FakePortfolioRepository();
        var useCase = new ImportPortfolioUseCase(repo, repo, repo);

        var items = new List<AddTransactionRequest>
        {
            new("2020-04-01", null, "Compra", "GOLL4", "Ações", 200, 10.01, 2002.0, ExternalId: "inv10:8"),
            new("2020-04-01", null, "Compra", "GOLL4", "Ações", 200, 10.01, 2002.0, ExternalId: "inv10:11"),
            new("2020-05-01", null, "Desdobramento", "GOLL4", "Ações BR", 400, 0, 0, ExternalId: "inv10:12", EventFactor: 2.0),
            new("2025-01-10", null, "Compra", "NVDA", "Stocks EUA", 2, 130.0, 260.0, Currency: "USD", ExternalId: "inv10:99"),
            new("2025-01-12", null, "Compra", "TESOURO-IPCA45", "Tesouro Direto", 1, 1200.0, 1200.0, ExternalId: "inv10:100")
        };

        var (ok, error, data) = await useCase.ExecuteAsync("uid-1", new ImportPortfolioRequest(items), CancellationToken.None);

        Assert.True(ok, error);
        Assert.Equal(5, data!.ImportedCount);
        Assert.Equal(0, data.SkippedDuplicatesCount);
        Assert.Equal(3, data.ConsolidatedAssetsCount);

        var goll = repo.Assets.Single(a => a.Ticker == "GOLL4");
        Assert.Equal(800, goll.Quantity);
        Assert.Equal(4004.0, goll.InvestedBrl, precision: 2);

        var nvda = repo.Assets.Single(a => a.Ticker == "NVDA");
        Assert.Equal("USD", nvda.Currency);

        var tesouro = repo.Assets.Single(a => a.Ticker == "TESOURO-IPCA45");
        Assert.Equal("Tesouro", tesouro.AssetClass);
    }

    [Fact]
    public async Task ImportPortfolio_RejectsBatchOver1000Items()
    {
        var repo = new FakePortfolioRepository();
        var useCase = new ImportPortfolioUseCase(repo, repo, repo);
        var tooMany = Enumerable.Range(1, 1001)
            .Select(i => new AddTransactionRequest("2025-01-01", null, "Compra", "PETR4", "Ações BR", 1, 30, 30, ExternalId: $"id:{i}"))
            .ToList();

        var (ok, error, data) = await useCase.ExecuteAsync("uid-1", new ImportPortfolioRequest(tooMany), CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("1000", error);
        Assert.Null(data);
    }

    [Fact]
    public async Task ExportPortfolio_GeneratesCsvWithEscapedQuotes()
    {
        var repo = new FakePortfolioRepository();
        repo.Transactions.Add(new PortfolioTransaction("tx1", "uid-1", "2026-01-10", "Negociação", "Compra", "WEGE3", "Ações BR", 5, 50, 250, 0, "Confirmado", "Nota, com \"aspas\""));
        var useCase = new ExportPortfolioUseCase(repo);

        var result = await useCase.ExecuteAsync("uid-1", "csv", CancellationToken.None);

        Assert.Equal("csv", result.Format);
        Assert.Contains("date,group,type,ticker", result.Content);
        Assert.Contains("\"Nota, com \"\"aspas\"\"\"", result.Content);
    }

    [Fact]
    public async Task ReconcileAndUpdateAssetValuation_UpdatesPrevidenciaManualBalanceAndMaterializesSummary()
    {
        var repo = new FakePortfolioRepository();
        repo.Transactions.Add(new PortfolioTransaction("tx1", "uid-1", "2020-09-30", "Negociação", "Compra", "PREV-IFM-B3", "Outros", 1, 400.00, 400.00, 0, "Confirmado", ""));
        repo.Transactions.Add(new PortfolioTransaction("tx2", "uid-1", "2026-12-15", "Negociação", "Compra", "PREV-IFM-B3", "Outros", 1, 2700.00, 2700.00, 0, "Confirmado", ""));

        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo);
        var recResult = await reconcile.ExecuteAsync("uid-1", CancellationToken.None);

        Assert.Equal(1, recResult.ConsolidatedAssetsCount);
        Assert.Equal(0, recResult.TotalBalanceBrl);
        Assert.Null(Assert.Single(repo.Assets).Pricing!.ValueBrl);
        Assert.NotNull(repo.Summary);
        Assert.Equal("2020-09", repo.Summary!.Returns!.Portfolio.Points.First().Input.Month);
        Assert.Empty(repo.Summary.MonthlyHistory);

        var updateVal = new UpdateAssetValuationUseCase(repo, repo, repo);
        var (ok, err, updated, _) = await updateVal.ExecuteAsync(
            "uid-1",
            "PREV-IFM-B3",
            new UpdateAssetValuationRequest(ManualBalanceBrl: 60000.00),
            CancellationToken.None);

        Assert.True(ok, err);
        Assert.Equal(60000.00, updated!.BalanceBrl, precision: 2);
        Assert.Equal(60000.00, repo.Summary!.TotalBalanceBrl, precision: 2);

        // Clearing manual balance with a curve switches back to compound yield accrual
        var (okClear, errClear, cleared, _) = await updateVal.ExecuteAsync(
            "uid-1",
            "PREV-IFM-B3",
            new UpdateAssetValuationRequest(
                YieldCurve: new YieldCurveConfig("pct_cdi", 100, "CDI"),
                ClearManualBalance: true),
            CancellationToken.None);

        Assert.True(okClear, errClear);
        Assert.Null(cleared!.ManualBalanceBrl);
        Assert.Null(cleared.Pricing!.ValueBrl);
        Assert.Equal("missing_rate", cleared.Pricing.Reason);
        Assert.NotEqual(60000.00, cleared.BalanceBrl);
    }

    [Fact]
    public async Task Reconcile_EnrichesListedAssetsAndConvertsCryptoUsdToBrl()
    {
        var repo = new FakePortfolioRepository();
        repo.Transactions.Add(new PortfolioTransaction("tx1", "uid-1", "2024-09-30", "Negociação", "Compra", "BTC", "Cripto", 0.00028692, 352397.87, 101.11, 0, "Confirmado", "", Currency: "BRL"));
        repo.Transactions.Add(new PortfolioTransaction("tx2", "uid-1", "2024-10-01", "Negociação", "Compra", "ROXO34", "BDRs", 1, 6.10, 6.10, 0, "Confirmado", "", Currency: "BRL"));

        var quoteProvider = new OfflineQuoteProvider(new Dictionary<string, LiveQuoteEntry>(StringComparer.OrdinalIgnoreCase)
        {
            ["BTC"] = new("BTC", 50000.0, -2.0, "USD", "yahoo", "2026-12-20T00:00:00Z") { Clock = new("yahoo", "2026-12-20T00:00:00Z", "UTC", "REGULAR", "2026-12-20T00:00:00Z", null, true) },
            ["ROXO34"] = new("ROXO34", 12.22, 1.5, "BRL", "yahoo", "2026-12-20T00:00:00Z") { Clock = new("yahoo", "2026-12-20T00:00:00Z", "UTC", "REGULAR", "2026-12-20T00:00:00Z", null, true) },
            ["USDBRL=X"] = new("USDBRL=X", 5.50, 0.1, "BRL", "yahoo", "2026-12-20T00:00:00Z") { Clock = new("yahoo", "2026-12-20T00:00:00Z", "UTC", "REGULAR", "2026-12-20T00:00:00Z", null, true) }
        });

        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo, null, quoteProvider);
        await reconcile.ExecuteAsync("uid-1", CancellationToken.None);

        var btc = repo.Assets.Single(a => a.Ticker == "BTC");
        Assert.Equal("Cripto", btc.AssetClass);
        Assert.Equal(275000.0, btc.CurrentPrice, precision: 2);
        Assert.Equal(78.90, btc.BalanceBrl, precision: 2);

        var roxo = repo.Assets.Single(a => a.Ticker == "ROXO34");
        Assert.Equal("BDRs", roxo.AssetClass);
        Assert.Equal(12.22, roxo.BalanceBrl, precision: 2);
    }

    internal sealed class FakePortfolioRepository : IPortfolioReader, IPortfolioCommitter, IPortfolioProjection,
        IOperationReceipts, IImportProgress, IClassTargets, IPortfolioRecovery, IPlanLedger
    {
        public async Task ReplaceAsync(PortfolioSnapshot basis, PlanLedgerChange change, IReadOnlyList<PortfolioAsset> assets,
            PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct)
        {
            var removed = Transactions.Where(t => change.Removals.Contains(t.Id)).ToList();
            await CommitAsync(basis, change.Additions, null, assets, summary, ct, receipt);
            Transactions.RemoveAll(t => change.Removals.Contains(t.Id));
            PlanQuotes.AddRange(change.Quotes);
            if (change.ArchivePrefix != null) Archives[receipt.OperationId] = new(change.ArchivePrefix, removed);
        }

        public Dictionary<string, PlanArchive> Archives { get; } = new();
        public Task<PlanArchive?> ReadArchiveAsync(string uid, string operationId, CancellationToken ct) =>
            Task.FromResult(Archives.GetValueOrDefault(operationId));

        public bool IsConfigured => true;
        public List<PortfolioAsset> Assets { get; } = [];
        public List<PortfolioTransaction> Transactions { get; } = [];
        public List<PlanQuote> PlanQuotes { get; } = [];
        public List<CustomProduct> Products { get; } = [];
        public Dictionary<string, double> Targets { get; } = new();
        public PortfolioConsolidatedSummary? Summary { get; private set; }
        public bool ResetCalled { get; private set; }

        public int SnapshotCalls { get; private set; }

        public Task<PortfolioSnapshot> ReadRecalculationBasisAsync(string uid, string? deleteId, CancellationToken ct) =>
            ReadCompleteAsync(uid, ct);

        public Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct)
        {
            SnapshotCalls++;
            return Task.FromResult(new PortfolioSnapshot(
                uid,
                [.. Assets],
                [.. Transactions],
                [.. Products],
                [],
                [],
                new Dictionary<string, double>(Targets),
                DateTimeOffset.UtcNow.ToString("O"),
                Summary, CoverageOverride ?? new PortfolioCoverage(Revision, Revision, Transactions.Count, Assets.Count, 0, true, "current") { ReadToken = "fake" })
            { PlanQuotes = [.. PlanQuotes] });
        }

        public long Revision { get; set; } = 17;
        public PortfolioCoverage? CoverageOverride { get; set; }

        private readonly Dictionary<(string, string), OperationReceipt> receipts = [];
        public Task<OperationReceipt?> FindOperationAsync(string uid, string id, CancellationToken ct) =>
            Task.FromResult(receipts.GetValueOrDefault((uid, id)));

        public Task<OperationReceipt> CancelOperationAsync(string uid, string id, CancellationToken ct) =>
            Task.FromResult(receipts.TryGetValue((uid, id), out var found) ? found :
                receipts[(uid, id)] = new(id, "cancel", "cancelled", null, null, null, DateTimeOffset.UtcNow, ""));

        private readonly Dictionary<(string, string), ImportProgress> imports = [];
        public Task<ImportProgress?> ReadImportAsync(string uid, string id, CancellationToken ct) =>
            Task.FromResult(imports.GetValueOrDefault((uid, id)));

        public Task CommitAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioTransaction> additions, string? deleteId,
            IReadOnlyList<PortfolioAsset> assets, PortfolioConsolidatedSummary summary, CancellationToken ct, OperationReceipt? receipt = null, ImportPublication? publication = null)
        {
            if (basis.Coverage!.Revision != Revision) throw new PortfolioConflictException("Conflito");
            if (receipt != null) receipts.Add((basis.OwnerId, receipt.OperationId), receipt);
            if (publication != null) imports[(basis.OwnerId, publication.Progress.Id)] = publication.Progress;
            Transactions.AddRange(additions);
            if (deleteId != null) Transactions.RemoveAll(t => t.Id == deleteId);
            Assets.Clear();
            Assets.AddRange(assets);
            Summary = summary;
            Revision++;
            return Task.CompletedTask;
        }

        public async Task AmendAsync(PortfolioSnapshot basis, PortfolioTransaction amended, IReadOnlyList<PortfolioAsset> assets,
            PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct)
        {
            await CommitAsync(basis, [], null, assets, summary, ct, receipt);
            Transactions[Transactions.FindIndex(t => t.Id == amended.Id)] = amended;
        }

        public long TargetVersion;
        public Task<TargetResult> SaveClassTargetsAsync(string uid, Dictionary<string, double> targets, long expected, CancellationToken ct)
        {
            lock (Targets)
            {
                if (expected != TargetVersion) return Task.FromResult(new TargetResult(false, TargetVersion, new(Targets), "conflict"));
                Targets.Clear();
                foreach (var kv in targets) Targets[kv.Key] = kv.Value;
                return Task.FromResult(new TargetResult(true, ++TargetVersion, new(Targets)));
            }
        }

        public Task PublishProjectionAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioAsset> assets,
            PortfolioConsolidatedSummary summary, OperationReceipt? receipt, CancellationToken ct) =>
            CommitAsync(basis, [], null, assets, summary, ct, receipt);

        public Task SaveConsolidatedSummaryAsync(string uid, PortfolioConsolidatedSummary summary, CancellationToken ct)
        {
            Summary = summary;
            return Task.CompletedTask;
        }

        public Task<ResetStatus?> ResumeResetAsync(string uid, string id, long revision, CancellationToken ct) =>
            throw new InvalidOperationException("Use o emulador para testar retomada.");
        public Task<ResetStatus?> ResetStatusAsync(string uid, string id, CancellationToken ct) =>
            throw new InvalidOperationException("Use o emulador para testar estado de recuperação.");
        public Task<ResetStatus> RestoreAsync(string uid, string id, CancellationToken ct) =>
            throw new InvalidOperationException("Use o emulador para testar restauração.");

        public Task<Dictionary<string, int>> ResetPortfolioCollectionsAsync(PortfolioSnapshot basis, CancellationToken ct)
        {
            ResetCalled = true;
            Summary = null;
            Revision++;
            var counts = new Dictionary<string, int>
            {
                ["assets"] = Assets.Count,
                ["transactions"] = Transactions.Count,
                ["customProducts"] = 0,
                ["corporateEventOverrides"] = 0
            };
            Assets.Clear();
            Transactions.Clear();
            return Task.FromResult(counts);
        }
    }
}
