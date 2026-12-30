using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

// Corrects a row recorded by hand, in one revision. The row keeps its id, so receipts, tax notes and links still find it.
public sealed class EditTransactionUseCase(IPortfolioReader reader, IPortfolioCommitter committer,
    IOperationReceipts receipts, ITreasuryPriceProvider? treasuryProvider = null,
    ILiveQuoteProvider? liveQuoteProvider = null, TimeProvider? clock = null, PortfolioReleases? releases = null,
    StatementSources? sources = null, IMarketEvidenceReader? evidence = null)
{
    public const string Action = "edit";
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public static EditTransactionIntent Intent(string id, EditTransactionRequest changes) => new(id, changes);

    public async Task<(bool Found, string? Error, EditTransactionResponse? Data)> ExecuteAsync(
        string uid, string transactionId, EditTransactionRequest req, PortfolioAttempt attempt, CancellationToken ct)
    {
        if (attempt.ExpectedRevision == null) throw new PortfolioConflictException("Informe a revisão da carteira.");
        var snapshot = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, Action, Intent(transactionId, req), ct))
            .RequireCurrent(_releases);
        if (snapshot.Transactions.FirstOrDefault(t => t.Id == transactionId) is not { } original) return (false, null, null);
        // A row that cannot change says so before anything about its fields.
        if (TransactionChange.Locked(original, sources) == null && Invalid(req, original) is { } error) return (true, error, null);

        var time = ConsolidationContextHelper.Capture(clock);
        var edited = original with
        {
            Date = req.Date,
            Type = req.Type,
            Group = req.Type == original.Type ? original.Group : AddTransactionUseCase.InferGroup(req.Type),
            Quantity = req.Quantity,
            UnitPrice = req.UnitPrice,
            // An amount that did not change keeps the places it was recorded with.
            TotalBrl = req.TotalBrl == original.TotalBrl ? original.TotalBrl : Math.Round(req.TotalBrl, 2),
            FeesBrl = req.FeesBrl == original.FeesBrl ? original.FeesBrl : Math.Round(req.FeesBrl, 2),
            Notes = req.Notes.Trim(),
            EventFactor = req.Type is "Desdobramento" or "Grupamento" ? original.EventFactor : null,
            UpdatedAt = time.Timestamp
        };
        TransactionChange.Require(snapshot, original, edited, sources);

        var rows = TransactionChange.Apply(snapshot.Transactions, original, edited);
        var (assets, summary) = await AddTransactionUseCase.RecalculateAsync(snapshot, rows, time, treasuryProvider, liveQuoteProvider, evidence, _releases, ct);
        var receipt = attempt.Confirm(edited.Id, checked(snapshot.Coverage!.Revision + 1), assets.Count);
        await committer.AmendAsync(snapshot, edited, assets, summary, receipt, ct);
        return (true, null, new(edited, assets.Count, time.Timestamp, receipt));
    }

    // Stricter than an inclusion on purpose: a correction must not leave a row the ledger reads in another way.
    private static string? Invalid(EditTransactionRequest req, PortfolioTransaction original)
    {
        if (!DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ||
            day.Year is < 1900 or > 2200)
            return "Data da transação deve estar no formato YYYY-MM-DD.";
        if (req.Type != FixedIncomeYieldEngine.Amortization && !PortfolioConstants.ValidTransactionTypes.Contains(req.Type, StringComparer.Ordinal))
            return $"Tipo de transação inválido: {req.Type}.";
        if (new[] { req.Quantity ?? 0, req.UnitPrice ?? 0, req.TotalBrl, req.FeesBrl }.Any(n => !double.IsFinite(n) || n is < 0 or > 1e12))
            return "Quantidade, preço, total e taxas não podem ser negativos.";
        if (req.Notes == null) return "Informe as notas, mesmo vazias.";
        var changed = req.Type != original.Type;
        var split = req.Type is "Desdobramento" or "Grupamento" or "Bonificação";
        if (req.TotalBrl == 0 && !split && (changed || original.TotalBrl != 0)) return "Informe o valor total.";
        // A position recorded in reais, without units, may stay so. No row loses the units it has.
        if ((req.Type is "Compra" or "Venda" || split && original.EventFactor is not > 0) && req.Quantity is not > 0 &&
            (changed || original.Quantity is > 0)) return "Informe a quantidade.";
        if (changed && string.IsNullOrWhiteSpace(original.Ticker) && req.Type is not ("Aporte" or "Retirada" or "Taxa/Corretagem"))
            return "Este tipo exige um ativo. Exclua o lançamento e registre de novo.";
        return null;
    }
}
