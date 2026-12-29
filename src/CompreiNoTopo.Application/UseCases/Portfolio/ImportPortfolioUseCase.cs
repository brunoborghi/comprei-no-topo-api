using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class ImportPortfolioUseCase(
    IPortfolioReader reader, IPortfolioCommitter committer, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    internal static PortfolioTransaction Map(string uid, AddTransactionRequest item, string now, string txId)
    {
        var normalizedClass = PortfolioConstants.NormalizeAssetClass(item.AssetClass);
        var normalizedCurrency = PortfolioConstants.NormalizeCurrency(item.Currency, item.AssetClass);
        return new PortfolioTransaction(
            Id: txId,
            OwnerId: uid,
            Date: item.Date.Trim(),
            Group: string.IsNullOrWhiteSpace(item.Group) ? AddTransactionUseCase.InferGroup(item.Type.Trim()) : item.Group.Trim(),
            Type: item.Type.Trim(),
            Ticker: string.IsNullOrWhiteSpace(item.Ticker) ? null : item.Ticker.Trim().ToUpperInvariant(),
            AssetClass: normalizedClass,
            Quantity: item.Quantity,
            UnitPrice: item.UnitPrice,
            // Investidor10 supplies the native USD total, including fractional cents.
            TotalBrl: normalizedCurrency == "USD" && item.ExternalId?.StartsWith("inv10:", StringComparison.Ordinal) == true
                ? item.TotalBrl : Math.Round(item.TotalBrl, 2),
            FeesBrl: Math.Round(item.FeesBrl ?? 0, 2),
            Status: string.IsNullOrWhiteSpace(item.Status) ? "Confirmado" : item.Status.Trim(),
            Notes: (item.Notes ?? string.Empty).Trim(),
            CustomProductId: item.CustomProductId,
            YieldCurve: item.YieldCurve,
            CreatedAt: now,
            UpdatedAt: now,
            Currency: normalizedCurrency,
            ExternalId: string.IsNullOrWhiteSpace(item.ExternalId) ? null : item.ExternalId.Trim(),
            EventFactor: item.EventFactor);
    }

    public async Task<(bool Ok, string? Error, ImportPortfolioResult? Data)> ExecuteAsync(
        string uid,
        ImportPortfolioRequest req,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        if (req.Transactions is null || req.Transactions.Count == 0)
            return (false, "Informe ao menos uma transação para importar.", null);

        if (req.Transactions.Count > 1000)
            return (false, "Limite máximo de 1000 transações por lote de importação.", null);

        var time = ConsolidationContextHelper.Capture(clock);
        var now = time.Timestamp;
        var incoming = new List<PortfolioTransaction>(req.Transactions.Count);
        var idx = 0;
        foreach (var item in req.Transactions)
        {
            if (string.IsNullOrWhiteSpace(item.Date) || item.Date.Trim().Length != 10)
                return (false, $"Transação #{idx + 1} com data inválida (esperado YYYY-MM-DD).", null);
            if (string.IsNullOrWhiteSpace(item.Type) || !AmortizationRule.Accepts(item.Type.Trim()))
                return (false, $"Transação #{idx + 1} com tipo inválido: {item.Type}.", null);

            var txId = $"imp_{Guid.NewGuid():N}";
            incoming.Add(Map(uid, item, now, txId));
            idx++;
        }

        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "import", req, ct)).RequireCurrent(_releases);
        var (newItems, skipped) = PortfolioConsolidationEngine.DeduplicateTransactions(snapshot.Transactions, incoming);

        if (AmortizationRule.Refused(snapshot, newItems) is { } unpaid)
            return (false, $"Transação #{incoming.IndexOf(unpaid) + 1}: {AmortizationRule.Message}", null);
        if (PlanQuoteBook.Refused(snapshot, newItems) is { } unitized)
            return (false, $"{unitized} é mantido em cotas. Use o extrato do plano.", null);
        var allTransactions = snapshot.Transactions.Concat(newItems).ToList();
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, allTransactions, ct);
        marketCtx = PlanQuoteBook.Attach(snapshot, allTransactions, _releases.ForMutation(allTransactions, marketCtx))!;
        marketCtx = await TwrMarketRefresh.ExtendAtAsync(marketCtx, allTransactions, liveQuoteProvider, ct, time.Instant);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, allTransactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            allTransactions, consolidated, marketContext: marketCtx, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };

        var receipt = attempt?.Confirm("import", checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        if (newItems.Count > 0 || receipt != null)
        {
            await committer.CommitAsync(snapshot, newItems, null, consolidated, summary, ct, receipt);
        }

        return (true, null, new ImportPortfolioResult(newItems.Count, skipped, consolidated.Count, now, receipt));
    }
}
