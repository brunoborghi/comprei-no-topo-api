using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public interface IPortfolioAlerts
{
    Task<List<PriceAlert>> ReadAsync(string uid, CancellationToken ct);
}

/// What the sources tell differently about the income of these tickers. Empty also when it could not be read.
public interface ISourceNoticeReader
{
    Task<List<SourceNotice>> ReadAsync(IReadOnlyCollection<string> tickers, CancellationToken ct);
}

public sealed class GetPortfolioUseCase(IPortfolioReader repository, IPortfolioAlerts? alerts = null,
    IPortfolioOverview? overview = null, TimeProvider? clock = null, PortfolioReleases? releases = null,
    ISettings? settings = null, ISourceNoticeReader? notices = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<PortfolioSnapshot> ExecuteAsync(string uid, CancellationToken ct, bool includeAlerts = false,
        bool useProjection = false)
    {
        var book = LiquidityNotice.Attach(await ReadAsync(uid, includeAlerts, useProjection, ct),
            ConsolidationContextHelper.Capture(clock).BusinessDate);
        // Only the whole portfolio shows notices: its other readers would pay for the read and drop them.
        if (!includeAlerts || notices is null || SourceNotice.Held(book) is not { Length: > 0 } held) return book;
        var found = await notices.ReadAsync(held, ct);
        return found.Count == 0 ? book : book with { SourceNotices = found };
    }

    private async Task<PortfolioSnapshot> ReadAsync(string uid, bool includeAlerts, bool useProjection, CancellationToken ct)
    {
        var snapshot = (useProjection && overview != null
            ? await overview.ReadOpeningAsync(uid, ct)
            : await repository.ReadCompleteAsync(uid, ct)).RequireComplete(uid);
        snapshot.RequireCurrent(_releases);
        if (includeAlerts && alerts is not null)
            snapshot = (snapshot with { PriceAlerts = await alerts.ReadAsync(uid, ct) }).RequireComplete(uid);
        if (snapshot.ConsolidatedSummary is null && snapshot.Transactions.Count > 0)
        {
            var time = ConsolidationContextHelper.Capture(clock);
            // There is no market data here. The rates come after the quotes, which only join the contracts to a context that exists.
            var (cdi, ipca) = FallbackRates.Read(settings);
            var context = PlanQuoteBook.Attach(snapshot, snapshot.Transactions, null) ?? new ConsolidationMarketContext();
            context = context with { CdiAnnualPct = cdi, IpcaAnnualPct = ipca };
            if (snapshot.Coverage!.Status == "legacy")
            {
                var existing = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
                snapshot = snapshot with
                {
                    Assets = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions, existing, context)
                };
                snapshot = snapshot with { Coverage = snapshot.Coverage with { AssetCount = snapshot.Assets.Count } };
            }
            var computed = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
                snapshot.Transactions,
                snapshot.Assets, marketContext: context);
            return snapshot with { ConsolidatedSummary = computed };
        }
        return snapshot;
    }
}
