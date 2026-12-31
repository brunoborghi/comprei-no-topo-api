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
        if (snapshot.OwnerId != uid || c is not { Complete: true, Rejected: 0, Revision: >= 0 } ||
            c.TransactionCount != snapshot.Transactions.Count || c.AssetCount != snapshot.Assets.Count ||
            snapshot.Transactions.Any(row => row.OwnerId != uid) || snapshot.Assets.Any(row => row.OwnerId != uid) ||
            snapshot.CustomProducts.Any(row => row.OwnerId != uid) || snapshot.CorporateEventOverrides.Any(row => row.OwnerId != uid) ||
            snapshot.PriceAlerts.Any(row => row.OwnerId != uid) || snapshot.PlanQuotes.Any(row => row.OwnerId != uid))
            throw new PortfolioConflictException("Cobertura incompleta. Nenhuma alteração foi aplicada.");
        return snapshot;
    }

    public static PortfolioSnapshot RequireCurrent(this PortfolioSnapshot snapshot, PortfolioReleases? releases = null)
    {
        releases ??= PortfolioReleases.Empty;
        if (snapshot.ConsolidatedSummary is { } saved && saved.DividendRelease != releases.Versions.Dividends &&
            (saved.DividendRelease != null || snapshot.Transactions.Any(t => t.Ticker != null && releases.Applies(t.Ticker))))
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

public interface IPortfolioReader
{
    bool IsConfigured { get; }
    Task<PortfolioSnapshot> ReadCompleteAsync(string uid, CancellationToken ct);

    // A calculation may start from a verified snapshot. Only the committer can
    // authorize publication, after re-reading the full book and matching its token.
    Task<PortfolioSnapshot> ReadRecalculationBasisAsync(string uid, string? deleteId, CancellationToken ct);
}

public interface ITaxInputsStore
{
    Task<TaxInputs> ReadTaxInputsAsync(string uid, long epoch, CancellationToken ct);
    Task SaveTaxInputsAsync(string uid, PortfolioCoverage coverage, TaxInputs inputs, CancellationToken ct);
}

public interface IClassTargets
{
    Task<TargetResult> SaveClassTargetsAsync(string uid, Dictionary<string, double> targets, long expected, CancellationToken ct);
}

public interface IOperationReceipts
{
    Task<OperationReceipt?> FindOperationAsync(string uid, string id, CancellationToken ct);
    Task<OperationReceipt> CancelOperationAsync(string uid, string id, CancellationToken ct);
}

public interface IImportProgress
{
    Task<ImportProgress?> ReadImportAsync(string uid, string id, CancellationToken ct);
}

/// <summary>Publishes changes, the projection, revision and optional operation or batch receipt atomically.</summary>
public interface IPortfolioCommitter
{
    Task CommitAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioTransaction> additions, string? deleteId,
        IReadOnlyList<PortfolioAsset> assets, PortfolioConsolidatedSummary summary, CancellationToken ct, OperationReceipt? receipt = null, ImportPublication? publication = null);

    /// <summary>Puts the row in place of the one with the same id. The count and the creation date stay.</summary>
    Task AmendAsync(PortfolioSnapshot basis, PortfolioTransaction amended, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct);
}

/// <summary>Rows to remove and to add, and the plan quotes that value them.</summary>
public sealed record PlanLedgerChange(IReadOnlyList<string> Removals, IReadOnlyList<PortfolioTransaction> Additions,
    IReadOnlyList<PlanQuote> Quotes)
{
    // Set on a migration: the removed rows are copied under the operation, with the
    // prefix of the rows that took their place, so the swap can be undone.
    public string? ArchivePrefix { get; init; }
}

public sealed record PlanArchive(string Prefix, IReadOnlyList<PortfolioTransaction> Rows);

/// <summary>Swaps plan rows and stores their quotes with the projection, revision and receipt, atomically.</summary>
public interface IPlanLedger
{
    Task ReplaceAsync(PortfolioSnapshot basis, PlanLedgerChange change, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt receipt, CancellationToken ct);

    /// <summary>The rows a migration removed, by the id of its operation. Null when there is none for this owner.</summary>
    Task<PlanArchive?> ReadArchiveAsync(string uid, string operationId, CancellationToken ct);
}

/// <summary>Can publish a new projection against a verified book, without adding or deleting transactions.</summary>
public interface IPortfolioProjection
{
    Task PublishProjectionAsync(PortfolioSnapshot basis, IReadOnlyList<PortfolioAsset> assets,
        PortfolioConsolidatedSummary summary, OperationReceipt? receipt, CancellationToken ct);
}

public interface IPortfolioRecovery
{
    Task<ResetStatus?> ResumeResetAsync(string uid, string id, long revision, CancellationToken ct);
    Task<ResetStatus?> ResetStatusAsync(string uid, string id, CancellationToken ct);
    Task<ResetStatus> RestoreAsync(string uid, string id, CancellationToken ct);
    Task<Dictionary<string, int>> ResetPortfolioCollectionsAsync(PortfolioSnapshot basis, CancellationToken ct);
}

public interface IPortfolioMaintenance
{
    bool IsConfigured { get; }
    Task RunReservedMaintenanceAsync(JobLease lease, bool recover, bool purge, Action<string> report, CancellationToken ct);
    Task PublishHistoryAsync(PortfolioSnapshot basis, IReadOnlyList<MonthlyWealthPoint> points,
        JobPublication publication, CancellationToken ct);
}

public interface ITreasuryPriceProvider
{
    Task<IReadOnlyDictionary<string, double>> GetSecondaryMarketUnitPricesAsync(CancellationToken ct);
    Task<(double CdiAnnualPct, double IpcaAnnualPct)> GetReferenceRatesAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<DateOnly, double>> GetHistoricalDailyCdiPctAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<(int Year, int Month), double>> GetHistoricalMonthlyIpcaPctAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetHistoricalMonthlyTreasuryPuAsync(CancellationToken ct);
    /// Daily redemption prices of the tickers asked for, of the whole life of the bond. With coupons, only the last year.
    /// A ticker without prices, or that two maturities share, is left out.
    Task<IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>> GetDailyTreasuryPuAsync(
        IReadOnlyCollection<string> tickers, CancellationToken ct);
    /// <summary>Official BCB PTAX (SGS 1) last USD/BRL value per month (`yyyy-MM`).</summary>
    Task<IReadOnlyDictionary<string, double>> GetHistoricalMonthlyPtaxUsdBrlAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<DateOnly, double>> GetDailyPtaxSalesAsync(CancellationToken ct);
}

public interface ILiveQuoteProvider
{
    Task<CandleResponsePayload?> GetDailyHistoryAsync(string symbol, CancellationToken ct);
    Task<CandleResponsePayload?> GetCandlesAsync(string symbol, string range, string interval, CancellationToken ct);
    Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct);
    Task<IReadOnlyDictionary<string, List<ServerCorporateEvent>>> GetCorporateEventsBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct);
    Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>> GetMonthlyClosesBatchAsync(
        IReadOnlyList<string> tickers,
        CancellationToken ct);
    /// The tickers still held go first where a source is rationed.
    Task<CorporateEventsBatch> GetCorporateEventsCoverageAsync(IReadOnlyList<string> tickers, CancellationToken ct,
        IReadOnlySet<string>? held = null);
    /// What is stored, without asking any source. Null when these closes are not in use.
    Task<TradedCloses?> GetTradedClosesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct);
}

public interface IClosesComparisonReader
{
    Task<SourceReading<ClosesComparison>> ReadAsync(CancellationToken ct);
}

public interface ISharedMarketRepository
{
    Task PublishOfficialEventsAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events, string? revision,
        CorporateEventsCacheWriteMeta? meta, CancellationToken ct, JobPublication? publication = null);
    Task<CorporateEventsCacheDocument?> ReadDividendBaseAsync(string ticker, CancellationToken ct);
    bool IsConfigured { get; }
    Task<SharedMarketSnapshot?> GetSnapshotAsync(string snapshotKey, CancellationToken ct);
    Task<IReadOnlyList<SharedMarketSnapshot>> ListSnapshotsAsync(CancellationToken ct);
    Task SaveSnapshotAsync(SharedMarketSnapshot snapshot, CancellationToken ct);
    Task UpsertCatalogEntryAsync(SharedCatalogEntry entry, CancellationToken ct);
    /// The last list saved with the name, or null. A list whose parts are not all there is not returned. Throws when the read fails.
    Task<SharedList?> GetSharedListAsync(string name, CancellationToken ct);
    /// Replaces the whole list at once.
    Task SaveSharedListAsync(string name, SharedList list, CancellationToken ct);
    Task<List<ServerCorporateEvent>?> GetCachedCorporateEventsAsync(string ticker, TimeSpan maxAge, CancellationToken ct);
    Task SaveCachedCorporateEventsAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events, CancellationToken ct);
    Task<CorporateEventsCacheDocument?> GetCorporateEventsCacheDocumentAsync(string ticker, CancellationToken ct);
    Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta);
    /// Stores the history and, when the market feed answered, the start of the covered range.
    /// Without the restatement version the stored one stays.
    Task SaveCorporateEventHistoryAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events, DateOnly? coveredFrom,
        CancellationToken ct, int? restatement = null);
    /// Records when each source answered or failed, without touching the events or their date.
    /// Only the instants given are written.
    Task SaveCorporateEventSourcesAsync(string ticker, IReadOnlyDictionary<string, SourceCollection> sources,
        string? brapiDividends, CancellationToken ct);
    /// The differences stored for each ticker that has a document, empty when there is none.
    Task<IReadOnlyDictionary<string, IReadOnlyList<DividendDivergence>>> GetDividendDivergencesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct);
    /// Replaces the list of differences between the settled events and brapi. Nothing else in the document changes.
    Task SaveDividendDivergencesAsync(string ticker, IReadOnlyList<DividendDivergence> divergences, CancellationToken ct);
    /// Counts one request to brapi before it is sent, across every instance. False when the day has no room.
    /// Throws when the count cannot be read or written.
    /// Seen is the last quota of the month this instance read, stored along with the count, and so is what is pending.
    Task<bool> TrySpendBrapiAsync(DateOnly today, bool quote, int daily, int quoteDaily, CancellationToken ct,
        BrapiUse? use = null, BrapiMonth? seen = null, BrapiPending? pending = null);
    /// Stores what is pending without counting a request. The first write of a UTC day, here or above, keeps the day before.
    Task RecordBrapiAsync(DateOnly today, int daily, BrapiPending pending, BrapiMonth? seen, CancellationToken ct);
    /// The days already over, from the given one, in order of date. Throws when they cannot be read.
    Task<IReadOnlyList<BrapiUsageDay>> ListBrapiDaysAsync(DateOnly from, CancellationToken ct);
    /// The stored count, or null before the first request. Throws when it cannot be read.
    Task<BrapiSpend?> GetBrapiSpendAsync(CancellationToken ct);
    Task<IReadOnlyDictionary<string, double>?> GetCachedMonthlyClosesAsync(string ticker, TimeSpan maxAge, CancellationToken ct);
    /// Stores the monthly closes of brapi beside the official ones, which do not change. False when there is no official series.
    Task<bool> SaveBrapiMonthlyClosesAsync(string ticker, IReadOnlyDictionary<string, double> monthly, CancellationToken ct);
    Task SaveCachedMonthlyClosesAsync(string ticker, IReadOnlyDictionary<string, double> monthlyCloses, CancellationToken ct);
    /// One document for each symbol asked for. A symbol without one is left out. Throws when the read fails.
    Task<IReadOnlyDictionary<string, DailyCloses>> GetDailyClosesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct);
    /// Replaces the document of each symbol, in batches. When it throws, the batches already sent stay.
    Task SaveDailyClosesAsync(IReadOnlyCollection<DailyCloses> documents, CancellationToken ct);
}
