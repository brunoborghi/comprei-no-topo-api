using Microsoft.Extensions.Logging;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;

namespace CompreiNoTopo.Infrastructure.Jobs;

// Legacy reports persisted monthly returns without their closing marks.
// Only migrate the chart projection. Never republish the ledger or return series.
internal sealed class WealthHistoryBackfill(IPortfolioMaintenance maintenance, JobReservations jobs,
    ITreasuryPriceProvider treasury, ILiveQuoteProvider quotes, ILogger<WealthHistoryBackfill> logger, PortfolioReleases releases,
    ISettings settings)
{
    /// Whether the history is as it should be: there was nothing to recover, or it was recovered.
    public async Task<bool> Recover(PortfolioSnapshot book, CancellationToken ct)
    {
        if (book.ConsolidatedSummary is not
            { Returns: { DailyTwr: { Months.Count: > 1 } daily } report, DividendsSummary: { } income } summary ||
            daily.Months.Any(m => m.ClosingBalanceBrl.HasValue) ||
            summary.MonthlyHistory.Count > 1 && summary.MonthlyHistory.Any(p => p.Month == daily.Months[^1].Month)) return true;

        var version = $"{book.Coverage!.Revision}/{book.Coverage.ReadToken}";
        return await jobs.RunAsync("history/" + book.OwnerId, version, TimeSpan.FromSeconds(75),
            async (lease, token) =>
            {
                if (lease.Step("history").Completed) return true;
                return await RebuildAsync(book, summary, report, daily, income, lease.Step("history"), token);
            }, ok => ok, ct);
    }

    private async Task<bool> RebuildAsync(PortfolioSnapshot book, PortfolioConsolidatedSummary summary,
        ReturnReport report, DailyTwr daily, DividendsConsolidatedSummary income, JobPublication publication, CancellationToken ct)
    {
        var (cdi, ipca) = FallbackRates.Read(settings);
        var context = releases.Attach(book.Transactions, new ConsolidationMarketContext(cdi, ipca,
            HistoricalDailyCdiPct: await treasury.GetHistoricalDailyCdiPctAsync(ct),
            DailyPtaxSales: await treasury.GetDailyPtaxSalesAsync(ct)));
        context = PlanQuoteBook.Attach(book, book.Transactions, context)!;
        context = await TwrMarketRefresh.ExtendAsync(context, book.Transactions, quotes, ct);
        context = AtOriginalCutoff(context, daily);
        var end = DateOnly.ParseExact(report.Through, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var replay = ObservedReturns.Build(book.Transactions, book.Assets, end, context, income).DailyTwr;
        if (replay == null) { logger.LogWarning("Monthly wealth recovery missing daily prices"); return false; }
        var points = RecoverPoints(summary, report, daily, replay);
        logger.LogInformation("Monthly wealth recovery: previous={Old}, matched={New}, months={Total}",
            summary.MonthlyHistory.Count, points.Count, daily.Months.Count);
        if (points.Count <= summary.MonthlyHistory.Count || points.Count < 2) return false;
        await maintenance.PublishHistoryAsync(book, points, publication, ct);
        return true;
    }

    internal static ConsolidationMarketContext AtOriginalCutoff(ConsolidationMarketContext context, DailyTwr daily)
    {
        // The market feed can advance between consolidation and replay. Preserve
        // each original cutoff independently, including the CDI publication lag.
        return context with
        {
            DailyBrlPrices = daily.LastQuoteDate is { } quote
                ? context.DailyBrlPrices?.Where(p => p.Key.Day <= quote).ToDictionary()
                : context.DailyBrlPrices,
            HistoricalDailyCdiPct = daily.LastCdiDate is { } cdi
                ? context.HistoricalDailyCdiPct?.Where(p => p.Key <= cdi).ToDictionary()
                : context.HistoricalDailyCdiPct
        };
    }

    internal static List<MonthlyWealthPoint> RecoverPoints(PortfolioConsolidatedSummary summary,
        ReturnReport report, DailyTwr daily, DailyTwr replay)
    {
        var verified = daily.Months.Zip(replay.Months)
            .TakeWhile(pair => pair.First.Month == pair.Second.Month && pair.First.ReturnPct.HasValue &&
                pair.First.ReturnPct == pair.Second.ReturnPct && pair.First.DietzPct == pair.Second.DietzPct)
            .Select(pair => pair.Second).ToList();
        var projected = ObservedReturns.Project(summary, report with { DailyTwr = daily with { Months = verified } });
        return summary.MonthlyHistory.Concat(projected.MonthlyHistory).DistinctBy(p => p.Month)
            .OrderBy(p => p.Month, StringComparer.Ordinal).ToList();
    }
}
