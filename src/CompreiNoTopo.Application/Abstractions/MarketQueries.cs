using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Application.Abstractions;

public interface IMarketDiscovery
{
    bool IsBrapiTokenConfigured { get; }
    Task<List<SearchResultItem>> GetUnifiedSearchAsync(string query, string? marketFilter, CancellationToken ct);
    Task<object> GetCatalogAsync(string market, string? search, string? sector, int limit, int page,
        CancellationToken ct, string? cursor);
    Task<DynamicAssetProfilePayload?> GetDynamicAssetProfileAsync(string ticker, CancellationToken ct);
    Task<List<ServerCorporateEvent>> ReadEventsAsync(string ticker, string range, CancellationToken ct);
}

public interface IMarketIntelligence
{
    int LoadedDumpsCount { get; }
    DumpStatusSummary GetDumpStatus();
    Task<MacroSnapshotPayload> GetMacroAsync(CancellationToken ct);
    Task<TreasurySnapshotPayload> GetTreasuryAsync(CancellationToken ct);
    Task<InvestorFlowPayload> GetInvestorFlowAsync(string range, CancellationToken ct);
    List<ServerCorporateEvent> GetCorporateEventsForTicker(string ticker);
    Task<CvmFinancialsPayload?> GetCvmFinancialsAsync(string ticker, CancellationToken ct);
}

public sealed record NewsPage(IReadOnlyList<NewsItemDto> Items, int Page, int Limit, int Total,
    bool Cached, object Coverage, string FetchedAt);

public interface IMarketMedia
{
    Task<NewsPage> ReadNewsAsync(NewsQuery query, CancellationToken ct);
    Task<LogoProxyResult> GetLogoAsync(string ticker, CancellationToken ct);
}

public interface IMarketCalendar
{
    Task<object> GetCalendarAsync(string? from, string? to, string? tickers, string? category,
        int? page, int? limit, CancellationToken ct, bool includeUndated);
}

public interface IOfficialIndicatorsReader
{
    Task<OfficialIndicators?> Read(string ticker, string category, CancellationToken ct);
}

public interface IConsolidatedMarketReader
{
    Task<ConsolidatedMarket?> ReadAsync(string ticker, string? category, CancellationToken ct);
}

public interface IInvestorAnalysis
{
    object GetStatus();
    Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct);
    Task<object> GenerateMarketBriefingAsync(MarketBriefingRequest body, CancellationToken ct);
    Task<object> AnalyzeImportAsync(AnalyzeImportRequest body, CancellationToken ct);
}

public class AnalysisUnavailableException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public interface ITickerRenameReader
{
    /// Reads only what is stored and never asks the provider. Never throws for the store.
    Task<TickerRenameNotice> ReadRenamesAsync(CancellationToken ct);
}

public interface IListedFundKindReader
{
    /// What the stored catalog says a ticker is ("fii", "fi-infra", "fi-agro", "fip", "fidc"...), without asking the provider.
    /// Null when the ticker or the catalog is not there.
    Task<string?> ReadKindAsync(string ticker, CancellationToken ct);
}

public interface IBrapiUsageReader
{
    /// Never throws for the store: a count that cannot be read comes as null.
    Task<BrapiUsage> ReadUsageAsync(CancellationToken ct);
    /// The last days, today included. Never throws for the store.
    Task<BrapiUsageHistory> ReadHistoryAsync(int days, CancellationToken ct);
}
