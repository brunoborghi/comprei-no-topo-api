using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.Abstractions;

public sealed class FirestoreUnavailableException(string message) : Exception(message);

public interface IPortfolioRepository
{
    bool IsConfigured { get; }
    Task<PortfolioSnapshot> GetSnapshotAsync(string uid, CancellationToken ct);
    Task SaveTransactionAndAssetsAsync(
        string uid,
        PortfolioTransaction transaction,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        CancellationToken ct);
    Task<bool> DeleteTransactionAndReconcileAsync(
        string uid,
        string transactionId,
        Func<IReadOnlyList<PortfolioTransaction>, IReadOnlyDictionary<string, PortfolioAsset>, IReadOnlyList<PortfolioAsset>> consolidator,
        CancellationToken ct);
    Task SaveClassTargetsAsync(string uid, Dictionary<string, double> targets, CancellationToken ct);
    Task SaveImportedTransactionsAndAssetsAsync(
        string uid,
        IReadOnlyList<PortfolioTransaction> newTransactions,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        CancellationToken ct);
    Task SaveConsolidatedPortfolioAsync(
        string uid,
        IReadOnlyList<PortfolioAsset> consolidatedAssets,
        PortfolioConsolidatedSummary summary,
        CancellationToken ct);
    Task SaveConsolidatedSummaryAsync(
        string uid,
        PortfolioConsolidatedSummary summary,
        CancellationToken ct);
    Task<Dictionary<string, int>> ResetPortfolioCollectionsAsync(string uid, CancellationToken ct);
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
}

public interface ILiveQuoteProvider
{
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
