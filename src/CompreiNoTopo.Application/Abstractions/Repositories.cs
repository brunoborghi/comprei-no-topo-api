using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.Abstractions;

public sealed class FirestoreUnavailableException(string message) : Exception(message);

public sealed class PortfolioConflictException(string message) : Exception(message);

public static class PortfolioIntegrity
{
    public static PortfolioSnapshot RequireComplete(this PortfolioSnapshot snapshot, string uid)
    {
        var c = snapshot.Coverage;
        if (snapshot.OwnerId != uid || c is not { Complete: true, Rejected: 0 } ||
            c.TransactionCount != snapshot.Transactions.Count || c.AssetCount != snapshot.Assets.Count)
            throw new PortfolioConflictException("Cobertura incompleta. Nenhuma alteração foi aplicada.");
        return snapshot;
    }

    public static PortfolioSnapshot RequireCurrent(this PortfolioSnapshot snapshot)
    {
        if (snapshot.ConsolidatedSummary is { } saved && saved.DividendRelease != DividendArchive.Version &&
            (saved.DividendRelease != null || snapshot.Transactions.Any(t => t.Ticker != null && DividendArchive.Applies(t.Ticker))))
            throw new PortfolioConflictException("Base de proventos alterada. Reconcilie a carteira antes de continuar.");
        var c = snapshot.Coverage;
        if (c is null || c.Status switch
        {
            "current" => c.ProjectionRevision != c.Revision,
            "legacy" => c.Revision != 0 || c.ProjectionRevision.HasValue,
            "empty" => c.AssetCount != 0 || c.TransactionCount != 0 || c.ProjectionRevision.HasValue,
            _ => true
        })
            throw new PortfolioConflictException("Projeção pendente. Reconcilie a carteira antes de continuar.");
        return snapshot;
    }
}

public interface IPortfolioRepository
{
    bool IsConfigured { get; }
    Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct);
    Task<TargetResult> SaveClassTargetsAsync(string uid, Dictionary<string, double> targets,long expected, CancellationToken ct);
    Task<OperationReceipt?> FindOperationAsync(string uid, string id, CancellationToken ct);
    Task<OperationReceipt> CancelOperationAsync(string uid, string id, CancellationToken ct);
    Task<ImportProgress?> ReadImportAsync(string uid, string id, CancellationToken ct);
    Task CommitAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioTransaction> additions, string? deleteId,
        IReadOnlyList<PortfolioAsset> assets, PortfolioConsolidatedSummary summary, CancellationToken ct, OperationReceipt? receipt = null, ImportPublication? publication = null);
    Task<ResetStatus?> ResumeResetAsync(string uid, string id, long revision, CancellationToken ct) => Task.FromResult<ResetStatus?>(null);
    Task<ResetStatus?> ResetStatusAsync(string uid, string id, CancellationToken ct) => throw new NotSupportedException();
    Task<ResetStatus> RestoreAsync(string uid, string id, CancellationToken ct) => throw new NotSupportedException();
    Task<Dictionary<string, int>> ResetPortfolioCollectionsAsync(PortfolioSnapshot basis, CancellationToken ct);
}

public interface ITreasuryPriceProvider
{
    Task<IReadOnlyDictionary<string, double>> GetSecondaryMarketUnitPricesAsync(CancellationToken ct);
    Task<(double CdiAnnualPct, double IpcaAnnualPct)> GetReferenceRatesAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<DateOnly, double>> GetHistoricalDailyCdiPctAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<DateOnly, double>>(new Dictionary<DateOnly, double>());
    Task<IReadOnlyDictionary<(int Year, int Month), double>> GetHistoricalMonthlyIpcaPctAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<(int Year, int Month), double>>(new Dictionary<(int Year, int Month), double>());
    Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetHistoricalMonthlyTreasuryPuAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>(
            new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase));
    /// <summary>Official BCB PTAX (SGS 1) last USD/BRL value per month (`yyyy-MM`).</summary>
    Task<IReadOnlyDictionary<string, double>> GetHistoricalMonthlyPtaxUsdBrlAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>(StringComparer.Ordinal));
    Task<IReadOnlyDictionary<DateOnly, double>> GetDailyPtaxSalesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<DateOnly, double>>(new Dictionary<DateOnly, double>());
}

public interface ILiveQuoteProvider
{
    Task<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>> RestoreDailyClosesAsync(
        IReadOnlyList<string> symbols, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>>(
            new Dictionary<string,IReadOnlyDictionary<DateOnly,double>>());
    Task<IReadOnlyDictionary<DateOnly,double>> GetClosedPricesAsync(string symbol, DateOnly after,
        DateOnly today, CancellationToken ct) =>
        DailyCloseHistory.ReadAsync(this, null, symbol, after, today, ct);
    Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct)
        => Task.FromResult<CandleResponsePayload?>(null);
    Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct);
    Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, List<ServerCorporateEvent>>>(
            new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase));
    Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetMonthlyClosesBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>>(
            new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase));
}

public interface ISharedMarketRepository
{
    async Task<IReadOnlyDictionary<string,IReadOnlyDictionary<DateOnly,double>>> ReadDailyBatchAsync(
        IReadOnlyList<string> symbols, CancellationToken ct)
    {
        var saved = new Dictionary<string,IReadOnlyDictionary<DateOnly,double>>();
        foreach (var symbol in symbols) saved[symbol] = await ReadDailyClosesAsync(symbol,ct);
        return saved;
    }
    Task<IReadOnlyDictionary<DateOnly,double>> ReadDailyClosesAsync(string symbol, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<DateOnly,double>>(new Dictionary<DateOnly,double>());
    Task AppendDailyClosesAsync(string symbol, IReadOnlyDictionary<DateOnly,double> closes, CancellationToken ct)
        => Task.CompletedTask;
    Task PublishOfficialEventsAsync(string ticker,IReadOnlyList<ServerCorporateEvent> events,string? revision,
        CorporateEventsCacheWriteMeta? meta,CancellationToken ct) =>
        SaveCachedCorporateEventsAsync(ticker,events,ct,meta);
    Task<CorporateEventsCacheDocument?> ReadDividendBaseAsync(string ticker, CancellationToken ct) =>
        GetCorporateEventsCacheDocumentAsync(ticker, ct);
    Task StageDividendAsync(DividendReview review, CancellationToken ct);
    Task<DividendReconciliationConfirmResult> PublishDividendAsync(string ticker, string source, string actor,
        string version, string key, Func<DateTimeOffset> clock, CancellationToken ct);
    bool IsConfigured { get; }
    Task<SharedMarketSnapshot?> GetSnapshotAsync(string snapshotKey, CancellationToken ct);
    Task<IReadOnlyList<SharedMarketSnapshot>> ListSnapshotsAsync(CancellationToken ct);
    Task SaveSnapshotAsync(SharedMarketSnapshot snapshot, CancellationToken ct);
    Task UpsertCatalogEntryAsync(SharedCatalogEntry entry, CancellationToken ct);
    Task<SystemConfigSnapshot?> GetSystemConfigAsync(CancellationToken ct);
    Task<List<ServerCorporateEvent>?> GetCachedCorporateEventsAsync(string ticker, TimeSpan maxAge, CancellationToken ct);
    Task SaveCachedCorporateEventsAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events, CancellationToken ct);
    Task<CorporateEventsCacheDocument?> GetCorporateEventsCacheDocumentAsync(string ticker, CancellationToken ct) =>
        Task.FromResult<CorporateEventsCacheDocument?>(null);
    Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta) =>
        SaveCachedCorporateEventsAsync(ticker, events, ct);
    Task ReplaceCorporateEventsCacheDocumentAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CorporateEventsCacheWriteMeta? meta,
        CancellationToken ct) =>
        SaveCachedCorporateEventsAsync(ticker, events, ct, meta);
    Task<IReadOnlyDictionary<string, double>?> GetCachedMonthlyClosesAsync(string ticker, TimeSpan maxAge, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, double>?>(null);
    Task SaveCachedMonthlyClosesAsync(string ticker, IReadOnlyDictionary<string, double> monthlyCloses, CancellationToken ct) =>
        Task.CompletedTask;
}
