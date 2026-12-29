using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

internal static class ConsolidationContextHelper
{
    internal static ConsolidationTime Capture(TimeProvider? clock)
    {
        var instant = (clock ?? TimeProvider.System).GetUtcNow();
        var local = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instant, "America/Sao_Paulo");
        return new(instant, DateOnly.FromDateTime(local.DateTime));
    }

    // Link compares every monthly input. The first mismatch invalidates the whole suffix.
    internal static ReturnReport? EligiblePrefix(PortfolioSnapshot basis, PortfolioReleases releases) =>
        basis.Coverage is { Status: "current", Complete: true, Rejected: 0 } coverage &&
        coverage.ProjectionRevision == coverage.Revision &&
        basis.ConsolidatedSummary is { Returns: { QualityVersion: 1, Version: "returns.v1" } report } summary &&
        summary.DividendRelease == releases.Versions.Dividends ? report : null;

    public static async Task<ConsolidationMarketContext> BuildAsync(
        ITreasuryPriceProvider? provider,
        IEnumerable<PortfolioTransaction> rows,
        CancellationToken ct)
    {
        if (provider is null)
        {
            return new ConsolidationMarketContext();
        }

        var ratesTask = provider.GetReferenceRatesAsync(ct);
        var treasuryTask = provider.GetSecondaryMarketUnitPricesAsync(ct);
        var treasuryHistoryTask = provider.GetHistoricalMonthlyTreasuryPuAsync(ct);
        var dailyCdiTask = provider.GetHistoricalDailyCdiPctAsync(ct);
        var monthlyIpcaTask = provider.GetHistoricalMonthlyIpcaPctAsync(ct);
        var monthlyPtaxTask = provider.GetHistoricalMonthlyPtaxUsdBrlAsync(ct);
        var dailyTreasuryTask = DailyTreasuryAsync();
        await Task.WhenAll(ratesTask, treasuryTask, treasuryHistoryTask, dailyCdiTask, monthlyIpcaTask, monthlyPtaxTask, dailyTreasuryTask);
        var (cdi, ipca) = (await ratesTask);
        return new ConsolidationMarketContext(
            CdiAnnualPct: cdi,
            IpcaAnnualPct: ipca,
            TreasuryUnitPrices: (await treasuryTask),
            HistoricalDailyCdiPct: (await dailyCdiTask),
            HistoricalMonthlyIpcaPct: (await monthlyIpcaTask),
            HistoricalMonthlyTreasuryPu: (await treasuryHistoryTask),
            DailyPtaxSales: (await monthlyPtaxTask).Count > 0 ? await provider.GetDailyPtaxSalesAsync(ct) : null,
            MonthlyUsdBrl: (await monthlyPtaxTask) is { Count: > 0 } ? (await monthlyPtaxTask) : null,
            DailyTreasuryPu: await dailyTreasuryTask);

        async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<DateOnly, double>>> DailyTreasuryAsync()
        {
            // After the price read, which may have just refreshed the history: it is not downloaded again.
            await treasuryTask;
            return await provider.GetDailyTreasuryPuAsync(TwrMarketRefresh.Bonds(rows), ct);
        }
    }
}
