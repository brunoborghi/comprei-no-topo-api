using System.Globalization;
using System.Text;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class AddTransactionUseCase(
    IPortfolioReader reader, IPortfolioCommitter committer, IOperationReceipts receipts,
    ITreasuryPriceProvider? treasuryProvider = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<(bool Ok, string? Error, AddTransactionResponse? Data)> ExecuteAsync(
        string uid,
        AddTransactionRequest req,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        if (string.IsNullOrWhiteSpace(req.Date) || req.Date.Trim().Length != 10)
            return (false, "Data da transação deve estar no formato YYYY-MM-DD.", null);

        var amortization = req.Type?.Trim() == FixedIncomeYieldEngine.Amortization;
        if (string.IsNullOrWhiteSpace(req.Type) || !amortization && !PortfolioConstants.ValidTransactionTypes.Contains(req.Type.Trim()))
            return (false, $"Tipo de transação inválido: {req.Type}.", null);

        if (string.IsNullOrWhiteSpace(req.AssetClass))
            return (false, "Classe de ativo obrigatória.", null);

        var normalizedAssetClass = PortfolioConstants.NormalizeAssetClass(req.AssetClass);
        var normalizedCurrency = PortfolioConstants.NormalizeCurrency(req.Currency, req.AssetClass);
        var time = ConsolidationContextHelper.Capture(clock);
        var now = time.Timestamp;
        var txId = PortfolioConsolidationEngine.SanitizeDocId($"tx_{time.Instant.ToUnixTimeMilliseconds()}_{Guid.NewGuid().ToString("N")[..6]}");
        var cleanTicker = string.IsNullOrWhiteSpace(req.Ticker) ? null : req.Ticker.Trim().ToUpperInvariant();
        var group = string.IsNullOrWhiteSpace(req.Group) ? InferGroup(req.Type.Trim()) : req.Group.Trim();

        var transaction = new PortfolioTransaction(
            Id: txId,
            OwnerId: uid,
            Date: req.Date.Trim(),
            Group: group,
            Type: req.Type.Trim(),
            Ticker: cleanTicker,
            AssetClass: normalizedAssetClass,
            Quantity: req.Quantity,
            UnitPrice: req.UnitPrice,
            TotalBrl: Math.Round(req.TotalBrl, 2),
            FeesBrl: Math.Round(req.FeesBrl ?? 0, 2),
            Status: string.IsNullOrWhiteSpace(req.Status) ? "Confirmado" : req.Status.Trim(),
            Notes: (req.Notes ?? string.Empty).Trim(),
            CustomProductId: req.CustomProductId,
            YieldCurve: req.YieldCurve,
            CreatedAt: now,
            UpdatedAt: now,
            Currency: normalizedCurrency,
            ExternalId: string.IsNullOrWhiteSpace(req.ExternalId) ? null : req.ExternalId.Trim(),
            EventFactor: req.EventFactor);

        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, "add", req, ct)).RequireCurrent(_releases);
        if (transaction.Type == "Compra" && !string.IsNullOrWhiteSpace(transaction.CustomProductId) &&
            !snapshot.CustomProducts.Any(product => product.Id == transaction.CustomProductId &&
                product.OwnerId == uid && string.Equals(product.Code.Trim(), cleanTicker, StringComparison.OrdinalIgnoreCase)))
            throw new PortfolioConflictException("Produto personalizado ausente ou divergente. Atualize a carteira.");
        // Principal comes back only on a fixed income position whose contract says it amortizes.
        if (amortization)
        {
            var held = snapshot.Transactions.Where(t => t.OwnerId == uid && PortfolioConstants.NormalizeAssetClass(t.AssetClass) == "Renda Fixa" &&
                string.Equals(t.Ticker?.Trim(), cleanTicker, StringComparison.OrdinalIgnoreCase)).ToList();
            var contract = transaction.CustomProductId ?? held.Select(t => t.CustomProductId).FirstOrDefault(id => id != null);
            if (normalizedAssetClass != "Renda Fixa" || transaction.TotalBrl <= 0 || held.Count == 0 ||
                !FixedIncomeYieldEngine.Amortizes(FixedIncomeYieldEngine.Contract(snapshot.CustomProducts, uid, contract, cleanTicker)))
                throw new PortfolioConflictException("Amortização exige uma posição de renda fixa com contrato que amortiza.");
        }
        if (PlanQuoteBook.Refused(snapshot, [transaction]) is { } unitized)
            throw new PortfolioConflictException($"{unitized} é mantido em cotas. Use o extrato do plano.");
        if (transaction.Type == "Venda" && transaction.Quantity is > 0)
        {
            var held = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, snapshot.Transactions)
                .Where(a => string.Equals(a.Ticker, cleanTicker, StringComparison.OrdinalIgnoreCase)
                    && a.AssetClass == normalizedAssetClass).Sum(a => a.Quantity);
            if (held + 1e-8 < transaction.Quantity)
                throw new PortfolioConflictException("Quantidade disponível insuficiente para a venda.");
        }
        var allTransactions = snapshot.Transactions.Concat([transaction]).ToList();
        var existingByTicker = snapshot.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase);
        var marketCtx = await ConsolidationContextHelper.BuildAsync(treasuryProvider, allTransactions, ct);
        marketCtx = PlanQuoteBook.Attach(snapshot, allTransactions, _releases.ForMutation(allTransactions, marketCtx))!;
        marketCtx = await TwrMarketRefresh.ExtendAtAsync(marketCtx, allTransactions, liveQuoteProvider, ct, time.Instant);
        var consolidated = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, allTransactions, existingByTicker, marketCtx);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            allTransactions, consolidated, marketContext: marketCtx, previous: ConsolidationContextHelper.EligiblePrefix(snapshot, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };

        var receipt = attempt?.Confirm(transaction.Id, checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await committer.CommitAsync(snapshot, [transaction], null, consolidated, summary, ct, receipt);
        return (true, null, new AddTransactionResponse(transaction, consolidated.Count, now, receipt));
    }

    internal static string InferGroup(string type) => type switch
    {
        "Compra" or "Venda" => "Negociação",
        "Aporte" or "Retirada" => "Fluxo externo",
        "Dividendo" or "Rendimento" or "JCP" => "Renda",
        "Desdobramento" or "Grupamento" or "Bonificação" or "Amortização" => "Evento corporativo",
        _ => "Custo"
    };
}
