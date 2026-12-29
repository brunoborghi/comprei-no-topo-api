using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class DeleteTransactionUseCase(IPortfolioReader reader, IPortfolioCommitter committer,
    IOperationReceipts receipts, ITreasuryPriceProvider? treasuryProvider = null,
    ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null,
    StatementSources? sources = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<(bool Found, DeleteTransactionResponse? Data)> ExecuteAsync(
        string uid,
        string transactionId,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "delete", transactionId, ct)).RequireCurrent(_releases);
        var remaining = snapshot.Transactions.Where(t => t.Id != transactionId).ToList();
        if (remaining.Count == snapshot.Transactions.Count) return (false, null);
        TransactionChange.Require(snapshot, snapshot.Transactions.First(t => t.Id == transactionId), null, sources);
        var time = ConsolidationContextHelper.Capture(clock);
        var context = _releases.HasDailyPrices
            ? _releases.ForMutation(remaining, await ConsolidationContextHelper.BuildAsync(treasuryProvider, remaining, ct))
            : _releases.Versions.Dividends == null ? null : _releases.ForMutation(remaining, new());
        context = PlanQuoteBook.Attach(snapshot, remaining, context);
        if (context != null) context = await TwrMarketRefresh.ExtendAtAsync(context, remaining, liveQuoteProvider, ct, time.Instant);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, remaining,
            snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            remaining, assets, marketContext: context, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };
        var receipt = attempt?.Confirm(transactionId, checked(snapshot.Coverage!.Revision + 1), assets.Count);
        await committer.CommitAsync(snapshot, [], transactionId, assets, summary, ct, receipt);
        var remainingAssets = assets.Count;
        return (true, new DeleteTransactionResponse(transactionId, remainingAssets, (clock ?? TimeProvider.System).GetUtcNow().ToString("O"), receipt));
    }
}
