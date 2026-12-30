using System.Security.Cryptography;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record StatementImportResult(bool Ok, StatementPreview Preview, int Imported, int Quotes, OperationReceipt? Receipt = null)
{
    public int Removed { get; init; }
}

public sealed record StatementRevertResult(bool Ok, int Restored, int Removed, OperationReceipt? Receipt = null);

// Any issuer: the source only reads the file. Records the months of a reconciled statement that the ledger does not hold yet:
// rows in plan units and their quotes, in one revision. Rows entered in reais
// block it, unless the caller asks to migrate: then they leave in the same revision and a copy is kept.
public sealed class ImportStatementUseCase(IPortfolioReader reader, IPlanLedger ledger, IOperationReceipts receipts,
    IStatementReader statements, StatementSources sources, ITreasuryPriceProvider? treasury = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null, IMarketEvidenceReader? evidence = null)
{
    public const string Action = "plan_statement";
    public const string RevertAction = "plan_revert";
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    // The attempt is bound to the exact file, source and mode: the same key with another statement is refused.
    public static string Intent(string? source, MemoryStream pdf, bool migrate = false) =>
        $"{source}:{(migrate ? "migrate" : "append")}:{Convert.ToHexString(SHA256.HashData(pdf.ToArray()))}";

    public async Task<StatementImportResult> ExecuteAsync(string uid, MemoryStream pdf, string? source,
        PortfolioAttempt attempt, CancellationToken ct, bool migrate = false)
    {
        if (attempt.ExpectedRevision == null) throw new PortfolioConflictException("Informe a revisão da prévia.");
        var basis = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, Action, Intent(source, pdf, migrate), ct))
            .RequireCurrent(_releases);
        var preview = PreviewStatementHandler.Compare(statements, sources, pdf, source, basis, migrate);
        if (!preview.Writable) return new(false, preview, 0, 0);

        var time = ConsolidationContextHelper.Capture(clock);
        var additions = preview.Rows.Where(r => r.Status == "new").Select(r => r.Transaction)
            .Concat(preview.Swap?.Pending ?? [])
            .Select(r => ImportPortfolioUseCase.Map(uid, r, time.Timestamp, $"imp_{Guid.NewGuid():N}")).ToList();
        var removals = preview.Swap?.Removed ?? [];
        var known = basis.PlanQuotes.Select(q => (q.Ticker, q.Day)).ToHashSet();
        var quotes = preview.Quotes.Select(q => new PlanQuote(uid, q.Ticker, PreviewStatementHandler.Day(q), q.Quote))
            .Where(q => !known.Contains((q.Ticker, q.Day))).ToList();
        if (additions.Count == 0 && quotes.Count == 0) return new(true, preview, 0, 0);

        var gone = removals.ToHashSet(StringComparer.Ordinal);
        var all = basis.Transactions.Where(t => !gone.Contains(t.Id)).Concat(additions).ToList();
        var book = basis with { PlanQuotes = [.. basis.PlanQuotes, .. quotes] };
        var (assets, summary, context) = await Recalculate(book, all, time, ct);
        // The swap may only move the plan. Recalculate the ledger as it was, under the same market
        // data, and require every other position to come out the same.
        if (gone.Count > 0)
        {
            var plan = sources.Plan(preview.Source)!.Tickers.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            (string, double, double, double)[] Others(IEnumerable<PortfolioAsset> positions) => positions
                .Where(a => !plan.Contains(a.Ticker)).OrderBy(a => a.Ticker, StringComparer.Ordinal)
                .Select(a => (a.Ticker, a.Quantity, a.BalanceBrl, a.InvestedBrl)).ToArray();
            var untouched = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, basis.Transactions,
                basis.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
            if (!Others(untouched).SequenceEqual(Others(assets)))
                return new(false, preview with
                {
                    Writable = false,
                    Issues = [.. preview.Issues, new("", "other_assets_changed", "A troca alteraria posições fora do plano.")]
                }, 0, 0);
        }
        var receipt = attempt.Confirm($"{preview.Source}:{preview.PlanId}:{preview.Through}", checked(basis.Coverage!.Revision + 1), assets.Count);
        await ledger.ReplaceAsync(basis, new(removals, additions, quotes)
        {
            ArchivePrefix = migrate && gone.Count > 0 ? $"{preview.Source}:{preview.PlanId}:" : null
        }, assets, summary, receipt, ct);
        return new(true, preview, additions.Count, quotes.Count, receipt) { Removed = removals.Count };
    }

    // Undoes a migration: the rows it wrote leave and the copy it kept comes back, in one revision.
    // Stored quotes stay. Without rows in plan units they value nothing.
    public async Task<StatementRevertResult> RevertAsync(string uid, string operationId, PortfolioAttempt attempt, CancellationToken ct)
    {
        if (attempt.ExpectedRevision == null) throw new PortfolioConflictException("Informe a revisão da carteira.");
        var basis = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, RevertAction, operationId, ct))
            .RequireCurrent(_releases);
        if (await ledger.ReadArchiveAsync(uid, operationId, ct) is not { Rows.Count: > 0 } archive) return new(false, 0, 0);
        var removals = basis.Transactions.Where(t => t.ExternalId?.StartsWith(archive.Prefix, StringComparison.OrdinalIgnoreCase) == true)
            .Select(t => t.Id).ToList();
        var held = basis.Transactions.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        if (removals.Count == 0 || archive.Rows.Any(t => t.OwnerId != uid || held.Contains(t.Id)))
            throw new PortfolioConflictException("A migração já foi desfeita ou o livro mudou depois dela.");

        var time = ConsolidationContextHelper.Capture(clock);
        var gone = removals.ToHashSet(StringComparer.Ordinal);
        var all = basis.Transactions.Where(t => !gone.Contains(t.Id)).Concat(archive.Rows).ToList();
        var (assets, summary, _) = await Recalculate(basis, all, time, ct);
        var receipt = attempt.Confirm(operationId, checked(basis.Coverage!.Revision + 1), assets.Count);
        await ledger.ReplaceAsync(basis, new(removals, archive.Rows, []), assets, summary, receipt, ct);
        return new(true, archive.Rows.Count, removals.Count, receipt);
    }

    private async Task<(List<PortfolioAsset>, PortfolioConsolidatedSummary, ConsolidationMarketContext)> Recalculate(
        PortfolioSnapshot book, List<PortfolioTransaction> all, ConsolidationTime time, CancellationToken ct)
    {
        var context = await ConsolidationContextHelper.ForMutationAsync(book, all, time, treasury, evidence, _releases, ct);
        context = await TwrMarketRefresh.ExtendAtAsync(context, all, liveQuoteProvider, ct, time.Instant);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, book.OwnerId, all,
            book.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            all, assets, marketContext: context, previous: ConsolidationContextHelper.EligiblePrefix(book, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };
        return (assets, summary, context);
    }
}
