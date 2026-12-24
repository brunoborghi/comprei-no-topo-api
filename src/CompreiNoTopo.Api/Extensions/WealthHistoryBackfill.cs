using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Api.Extensions;

// Legacy reports persisted monthly returns without their closing marks.
// Only migrate the chart projection. Never republish the ledger or return series.
internal sealed class WealthHistoryBackfill(FirestoreDbFactory factory, IConfiguration config,
    IPortfolioRepository portfolios, ITreasuryPriceProvider treasury, ILiveQuoteProvider quotes,
    ILogger<WealthHistoryBackfill> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!factory.IsConfigured) return;
        foreach (var uid in (config["Market:OfficialOwners"] ?? "").Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (uid.Contains('/')) continue;
            try { await Recover(uid,ct); }
            catch (Exception e) when (!ct.IsCancellationRequested)
            { logger.LogWarning("Monthly wealth recovery deferred: {Reason}",e.GetType().Name); }
        }
    }

    private async Task Recover(string uid,CancellationToken ct)
    {
        var doc = factory.GetRequiredDb().Collection("users").Document(uid)
            .Collection("consolidated").Document("summary");
        var before = await doc.GetSnapshotAsync(ct);
        if (!before.Exists || !before.TryGetValue<long>("projectionRevision",out var revision)) return;
        // A previous recovery may have verified only the completed months.
        if (before.TryGetValue<List<object>>("monthlyHistory",out var existing) &&
            existing.Count>1 && existing[^1] is Dictionary<string,object> last &&
            before.TryGetValue<Timestamp>("updatedAt",out var updated) &&
            last.GetValueOrDefault("month") as string == TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
                updated.ToDateTime(),"America/Sao_Paulo").ToString("yyyy-MM")) return;
        var book = (await portfolios.ReadCompleteAsync(uid,ct)).RequireComplete(uid).RequireCurrent();
        if (book.Coverage?.Revision != revision || book.ConsolidatedSummary is not
            { Returns: { DailyTwr: { Months.Count: > 1 } daily } report, DividendsSummary: {} income } summary ||
            daily.Months.Any(m=>m.ClosingBalanceBrl.HasValue) ||
            summary.MonthlyHistory.Count>1 && summary.MonthlyHistory.Any(p=>p.Month==daily.Months[^1].Month)) return;

        var context = TwrPrivateRelease.Attach(book.Transactions,ReturnPriceRelease.Attach(new ConsolidationMarketContext(
            HistoricalDailyCdiPct: await treasury.GetHistoricalDailyCdiPctAsync(ct),
            DailyPtaxSales: await treasury.GetDailyPtaxSalesAsync(ct))));
        context = await TwrMarketRefresh.ExtendAsync(context,book.Transactions,quotes,ct);
        context = AtOriginalCutoff(context,daily);
        var end = DateOnly.ParseExact(report.Through,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        var replay = ObservedReturns.Build(book.Transactions,book.Assets,end,context,income).DailyTwr;
        if (replay == null) { logger.LogWarning("Monthly wealth recovery missing daily prices"); return; }
        var points = RecoverPoints(summary,report,daily,replay);
        logger.LogInformation("Monthly wealth recovery: previous={Old}, matched={New}, months={Total}",
            summary.MonthlyHistory.Count,points.Count,daily.Months.Count);
        if (points.Count <= summary.MonthlyHistory.Count || points.Count < 2) return;
        var rows = points.Select(p=>new Dictionary<string,object> {
            ["month"]=p.Month, ["label"]=p.Label, ["wealthBrl"]=p.WealthBrl, ["investedBrl"]=p.InvestedBrl
        }).ToList();
        await doc.UpdateAsync(new Dictionary<string,object> { ["monthlyHistory"]=rows },
            Google.Cloud.Firestore.Precondition.LastUpdated(before.UpdateTime!.Value),ct);
    }

    internal static ConsolidationMarketContext AtOriginalCutoff(ConsolidationMarketContext context, DailyTwr daily)
    {
        // The market feed can advance between consolidation and replay. Preserve
        // each original cutoff independently, including the CDI publication lag.
        return context with
        {
            DailyBrlPrices = daily.LastQuoteDate is {} quote
                ? context.DailyBrlPrices?.Where(p=>p.Key.Day<=quote).ToDictionary()
                : context.DailyBrlPrices,
            HistoricalDailyCdiPct = daily.LastCdiDate is {} cdi
                ? context.HistoricalDailyCdiPct?.Where(p=>p.Key<=cdi).ToDictionary()
                : context.HistoricalDailyCdiPct
        };
    }

    internal static List<MonthlyWealthPoint> RecoverPoints(PortfolioConsolidatedSummary summary,
        ReturnReport report,DailyTwr daily,DailyTwr replay)
    {
        var verified = daily.Months.Zip(replay.Months)
            .TakeWhile(pair=>pair.First.Month==pair.Second.Month && pair.First.ReturnPct.HasValue &&
                pair.First.ReturnPct==pair.Second.ReturnPct && pair.First.DietzPct==pair.Second.DietzPct)
            .Select(pair=>pair.Second).ToList();
        var projected = ObservedReturns.Project(summary,report with { DailyTwr=daily with { Months=verified } });
        return summary.MonthlyHistory.Concat(projected.MonthlyHistory).DistinctBy(p=>p.Month)
            .OrderBy(p=>p.Month,StringComparer.Ordinal).ToList();
    }
}
