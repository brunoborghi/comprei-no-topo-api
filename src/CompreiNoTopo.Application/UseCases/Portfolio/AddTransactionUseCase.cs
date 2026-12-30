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
    TimeProvider? clock = null, PortfolioReleases? releases = null, IMarketEvidenceReader? evidence = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public async Task<(bool Ok, string? Error, AddTransactionResponse? Data)> ExecuteAsync(
        string uid,
        AddTransactionRequest req,
        CancellationToken ct, PortfolioAttempt? attempt = null)
    {
        if (string.IsNullOrWhiteSpace(req.Date) || req.Date.Trim().Length != 10)
            return (false, "Data da transação deve estar no formato YYYY-MM-DD.", null);

        if (string.IsNullOrWhiteSpace(req.Type) || !AmortizationRule.Accepts(req.Type.Trim()))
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
        if (MissingProduct(snapshot, transaction))
            throw new PortfolioConflictException("Produto personalizado ausente ou divergente. Atualize a carteira.");
        if (AmortizationRule.Refused(snapshot, [transaction]) != null)
            throw new PortfolioConflictException(AmortizationRule.Message);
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
        var (consolidated, summary) = await RecalculateAsync(snapshot, allTransactions, time, treasuryProvider, liveQuoteProvider, evidence, _releases, ct);

        var receipt = attempt?.Confirm(transaction.Id, checked(snapshot.Coverage!.Revision + 1), consolidated.Count);
        await committer.CommitAsync(snapshot, [transaction], null, consolidated, summary, ct, receipt);
        return (true, null, new AddTransactionResponse(transaction, consolidated.Count, now, receipt));
    }

    internal static bool MissingProduct(PortfolioSnapshot book, PortfolioTransaction t) =>
        t.Type == "Compra" && !string.IsNullOrWhiteSpace(t.CustomProductId) &&
        !book.CustomProducts.Any(product => product.Id == t.CustomProductId && product.OwnerId == book.OwnerId &&
            string.Equals(product.Code.Trim(), t.Ticker?.Trim(), StringComparison.OrdinalIgnoreCase));

    // The projection of a book that is about to hold these rows. Shared with the edit and the deletion, so all publish the same numbers.
    internal static async Task<(List<PortfolioAsset> Assets, PortfolioConsolidatedSummary Summary)> RecalculateAsync(
        PortfolioSnapshot book, List<PortfolioTransaction> rows, ConsolidationTime time, ITreasuryPriceProvider? treasury,
        ILiveQuoteProvider? quotes, IMarketEvidenceReader? evidence, PortfolioReleases releases, CancellationToken ct)
    {
        var context = await ConsolidationContextHelper.ForMutationAsync(book, rows, time, treasury, evidence, releases, ct);
        context = await TwrMarketRefresh.ExtendAtAsync(context, rows, quotes, ct, time.Instant);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, book.OwnerId, rows,
            book.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            rows, assets, marketContext: context, previous: ConsolidationContextHelper.EligiblePrefix(book, releases))
            with
        { DividendRelease = releases.Versions.Dividends };
        return (assets, summary);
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
