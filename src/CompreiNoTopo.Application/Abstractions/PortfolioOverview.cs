using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.Abstractions;

public sealed record PortfolioSummaryView(
    string OwnerId, long Revision, long ImportEpoch, int TransactionCount, int AssetCount,
    double TotalBalanceBrl, double TotalInvestedBrl, double TotalProfitBrl,
    double TotalProfitPct, DateTimeOffset PublishedAt);

public sealed record PortfolioPositionPage(
    string OwnerId, long Revision, int Total, IReadOnlyList<PortfolioAsset> Items, string? NextAfter);

public interface IPortfolioOverview
{
    Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct);
    Task<PortfolioPositionPage> ReadPositionsAsync(string owner, long revision, int size, string? after, CancellationToken ct);
    Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct);
}
