using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public interface IPortfolioAlerts
{
    Task<List<PriceAlert>> ReadAsync(string uid, CancellationToken ct);
}

public sealed class GetPortfolioUseCase(IPortfolioReader repository, IPortfolioAlerts? alerts = null,
    IPortfolioOverview? overview = null, TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<PortfolioSnapshot> ExecuteAsync(string uid, CancellationToken ct, bool includeAlerts = false,
        bool useProjection = false) => LiquidityNotice.Attach(await ReadAsync(uid, includeAlerts, useProjection, ct),
            ConsolidationContextHelper.Capture(clock).BusinessDate);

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
            var context = PlanQuoteBook.Attach(snapshot, snapshot.Transactions, null);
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
