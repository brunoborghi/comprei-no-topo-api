using System.Diagnostics.Metrics;
using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class QueryLedgerHandler(ILedgerReader reader, IMarketEvidenceReader evidence, TimeProvider clock,
    PortfolioReleases? releases = null)
{
    private static readonly Meter Meter = new("CompreiNoTopo.Ledger");
    private static readonly Counter<long> Reads = Meter.CreateCounter<long>("ledger.reads");
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    public async Task<LedgerPage> ExecuteAsync(
        string ownerId, LedgerFilter filter, string? cursor, string? exportQuery, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        if (!filter.Valid) throw new ArgumentException("Filtro de extrato inválido.", nameof(filter));
        ct.ThrowIfCancellationRequested();
        if (cursor != null && exportQuery != null ||
            LedgerIndex.IsPaged(exportQuery) && !LedgerIndex.Supports(filter))
            throw new LedgerRestartException();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), SaoPaulo).DateTime);
        var reason = exportQuery != null ? "export" : filter.View != "transactions" ? filter.View :
            filter.Q != null ? "search" : !LedgerIndex.Supports(filter) ? "filter" : null;
        if (reason == null && reader is ITransactionPageReader pages && (cursor == null || LedgerIndex.IsPaged(cursor)))
        {
            var page = await pages.ReadPageAsync(ownerId, today, filter, cursor, ct);
            if (page != null)
            {
                Record("page");
                return page;
            }
        }
        if (LedgerIndex.IsPaged(cursor)) throw new LedgerRestartException();
        Record("full." + (reason ?? "unavailable"));
        var snapshot = await reader.ReadPortfolioAsync(ownerId, ct);
        // A ticker must not reach any provider before the owner and revision have been checked.
        LedgerQuery.ValidateSnapshot(snapshot, ownerId, releases);
        var market = filter.View == "transactions" ? null : await evidence.ReadMarketAsync(snapshot, ct);
        ct.ThrowIfCancellationRequested();
        return LedgerQuery.Build(snapshot, ownerId, today, filter, market, cursor, exportQuery, releases);
    }

    private static void Record(string path)
    {
        Reads.Add(1, new KeyValuePair<string, object?>("path", path));
    }
}
