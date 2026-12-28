using System.Security.Cryptography;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record StatementImportResult(bool Ok, StatementPreview Preview, int Imported, int Quotes, OperationReceipt? Receipt = null);

// Any issuer: the source only reads the file. Records the months of a reconciled statement that the ledger does not hold yet:
// rows in plan units and their quotes, in one revision. Rows entered in reais
// block it until they are migrated.
public sealed class ImportStatementUseCase(IPortfolioReader reader, IPlanLedger ledger, IOperationReceipts receipts,
    IStatementReader statements, StatementSources sources, ITreasuryPriceProvider? treasury = null, ILiveQuoteProvider? liveQuoteProvider = null,
    TimeProvider? clock = null, PortfolioReleases? releases = null)
{
    public const string Action = "plan_statement";
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    // The attempt is bound to the exact file and source: the same key with another statement is refused.
    public static string Intent(string? source, MemoryStream pdf) =>
        $"{source}:{Convert.ToHexString(SHA256.HashData(pdf.ToArray()))}";

    public async Task<StatementImportResult> ExecuteAsync(string uid, MemoryStream pdf, string? source,
        PortfolioAttempt attempt, CancellationToken ct)
    {
        if (attempt.ExpectedRevision == null) throw new PortfolioConflictException("Informe a revisão da prévia.");
        var basis = (await PortfolioWrite.ReadBasisAsync(reader, receipts, uid, attempt, Action, Intent(source, pdf), ct))
            .RequireCurrent(_releases);
        var preview = PreviewStatementHandler.Compare(statements, sources, pdf, source, basis);
        if (!preview.Writable) return new(false, preview, 0, 0);

        var time = ConsolidationContextHelper.Capture(clock);
        var additions = preview.Rows.Where(r => r.Status == "new")
            .Select(r => ImportPortfolioUseCase.Map(uid, r.Transaction, time.Timestamp, $"imp_{Guid.NewGuid():N}")).ToList();
        var known = basis.PlanQuotes.Select(q => (q.Ticker, q.Day)).ToHashSet();
        var quotes = preview.Quotes.Select(q => new PlanQuote(uid, q.Ticker, PreviewStatementHandler.Day(q), q.Quote))
            .Where(q => !known.Contains((q.Ticker, q.Day))).ToList();
        if (additions.Count == 0 && quotes.Count == 0) return new(true, preview, 0, 0);

        var all = basis.Transactions.Concat(additions).ToList();
        var book = basis with { PlanQuotes = [.. basis.PlanQuotes, .. quotes] };
        var context = PlanQuoteBook.Attach(book, all,
            _releases.ForMutation(all, await ConsolidationContextHelper.BuildAsync(treasury, ct)))!;
        context = await TwrMarketRefresh.ExtendAtAsync(context, all, liveQuoteProvider, ct, time.Instant);
        var assets = PortfolioConsolidationEngine.ConsolidatePositions(time, uid, all,
            basis.Assets.ToDictionary(a => a.Ticker, StringComparer.OrdinalIgnoreCase), context);
        var summary = PortfolioConsolidationEngine.BuildConsolidatedSummary(time,
            all, assets, marketContext: context, previous: ConsolidationContextHelper.EligiblePrefix(basis, _releases))
            with
        { DividendRelease = _releases.Versions.Dividends };
        var receipt = attempt.Confirm($"{preview.Source}:{preview.PlanId}:{preview.Through}", checked(basis.Coverage!.Revision + 1), assets.Count);
        await ledger.ReplaceAsync(basis, new([], additions, quotes), assets, summary, receipt, ct);
        return new(true, preview, additions.Count, quotes.Count, receipt);
    }
}
