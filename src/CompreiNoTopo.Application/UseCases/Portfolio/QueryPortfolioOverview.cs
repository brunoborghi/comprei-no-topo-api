using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class QueryPortfolioOverview(IPortfolioOverview reader)
{
    public async Task<PortfolioSummaryView> SummaryAsync(string owner, CancellationToken ct)
    {
        var result = await reader.ReadSummaryAsync(owner, ct);
        if (result.OwnerId != owner || result.Revision < 1 || result.ImportEpoch < 0 ||
            result.TransactionCount < 0 || result.AssetCount < 0 || result.PublishedAt == default ||
            !double.IsFinite(result.TotalBalanceBrl) || !double.IsFinite(result.TotalInvestedBrl) ||
            !double.IsFinite(result.TotalProfitBrl) || !double.IsFinite(result.TotalProfitPct))
            throw new PortfolioConflictException("Resumo incompatível com a carteira.");
        return result;
    }

    public async Task<PortfolioPositionPage?> PositionsAsync(
        string owner, long revision, int size, string? after, CancellationToken ct)
    {
        if (revision < 1 || size is < 1 or > 250 ||
            after is not null && (string.IsNullOrWhiteSpace(after) || after is "." or ".." ||
                after.Contains('/') || System.Text.Encoding.UTF8.GetByteCount(after) > 1500))
            return null;
        var page = await reader.ReadPositionsAsync(owner, revision, size, after, ct);
        if (page.OwnerId != owner || page.Revision != revision || page.Items.Count > size ||
            page.Items.Count > page.Total || page.Items.Any(a => a.OwnerId != owner || string.IsNullOrEmpty(a.Id)) ||
            page.Items.DistinctBy(a => a.Id).Count() != page.Items.Count ||
            page.NextAfter != null && (page.Items.Count != size || page.NextAfter != page.Items[^1].Id))
            throw new PortfolioConflictException("Página de posições incompatível com a carteira.");
        return page;
    }
}
