using CompreiNoTopo.Application.Abstractions;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class QueryLedgerHandler(ILedgerReader reader, IMarketEvidenceReader evidence, TimeProvider clock)
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    public async Task<LedgerPage> ExecuteAsync(
        string ownerId, LedgerFilter filter, string? cursor, string? exportQuery, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerId);
        if (!filter.Valid) throw new ArgumentException("Filtro de extrato inválido.", nameof(filter));
        var snapshot = await reader.ReadPortfolioAsync(ownerId, ct);
        // A ticker must not reach any provider before the owner and revision have been checked.
        LedgerQuery.ValidateSnapshot(snapshot, ownerId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), SaoPaulo).DateTime);
        var market = filter.View == "transactions" ? null : await evidence.ReadMarketAsync(snapshot, ct);
        ct.ThrowIfCancellationRequested();
        return LedgerQuery.Build(snapshot, ownerId, today, filter, market, cursor, exportQuery);
    }
}
