using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.Abstractions;

public sealed record PortfolioSummaryView(
    string OwnerId, long Revision, long ImportEpoch, int TransactionCount, int AssetCount,
    double TotalBalanceBrl, double TotalInvestedBrl, double TotalProfitBrl,
    double TotalProfitPct, DateTimeOffset PublishedAt);

public sealed record PortfolioPositionPage(
    string OwnerId, long Revision, int Total, IReadOnlyList<PortfolioAsset> Items, string? NextAfter);

/// <summary>Stored daily series of one published revision. From and Through are its first and last day.</summary>
public sealed record WealthDailySeries(string OwnerId, long Revision, string From, string Through,
    IReadOnlyList<WealthDailyPoint> Days);

public sealed record WealthDailyPoint(string Date, double BalanceBrl, double NetFlowBrl, bool Estimated, bool Adjusted);

/// <summary>Revision, From and Through are null only when there is no stored series.</summary>
public sealed record WealthDailyView(long? Revision, string? From, string? Through,
    IReadOnlyList<WealthDailyPoint> Days, bool Unavailable);

public interface IPortfolioOverview
{
    Task<WealthDailySeries?> ReadWealthDailyAsync(string owner, CancellationToken ct);
    Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct);
    Task<PortfolioPositionPage> ReadPositionsAsync(string owner, long revision, int size, string? after, CancellationToken ct);
    Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct);
}
