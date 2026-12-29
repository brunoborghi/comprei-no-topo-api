using System.Globalization;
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

    private const int DefaultWealthDays = 370;

    // Null means an invalid period. The default period ends on the last day of the stored series.
    public async Task<WealthDailyView?> WealthDailyAsync(string owner, string? from, string? to, CancellationToken ct)
    {
        DateOnly start = default, end = default;
        if (from != null && !Day(from, out start) || to != null && !Day(to, out end) ||
            from != null && to != null && start > end) return null;
        var series = await reader.ReadWealthDailyAsync(owner, ct);
        if (series == null) return new(null, null, null, [], true);
        if (series.OwnerId != owner || series.Revision < 1 || !Day(series.Through, out var through))
            throw new PortfolioConflictException("Série diária incompatível com a carteira.");
        if (to == null) end = through;
        if (from == null) start = end.DayNumber < DefaultWealthDays ? DateOnly.MinValue : end.AddDays(1 - DefaultWealthDays);
        string first = Iso(start), last = Iso(end);
        return new(series.Revision, series.From, series.Through, series.Days.Where(d =>
            string.CompareOrdinal(d.Date, first) >= 0 && string.CompareOrdinal(d.Date, last) <= 0).ToList(), false);

        static bool Day(string text, out DateOnly day) => DateOnly.TryParseExact(text, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
        static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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
