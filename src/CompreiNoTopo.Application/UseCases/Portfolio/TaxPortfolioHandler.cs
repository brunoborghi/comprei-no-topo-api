using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class TaxPortfolioHandler(IPortfolioReader reader, ITaxInputsStore taxes, TimeProvider clock,
    PortfolioReleases? releases = null, IListedFundKindReader? fundKinds = null)
{
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
    private DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), SaoPaulo).DateTime);

    private async Task<PortfolioSnapshot> CurrentAsync(string uid, CancellationToken ct) =>
        (await reader.ReadCompleteAsync(uid, ct)).RequireComplete(uid).RequireCurrent(releases);

    // By the ticker as the assessment reads it. A kind that cannot be read leaves only its fund to be checked.
    private async Task<Dictionary<string, string?>> KindsAsync(PortfolioSnapshot book, CancellationToken ct)
    {
        var kinds = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (fundKinds == null) return kinds;
        foreach (var symbol in book.Transactions.Where(t => t.AssetClass is "FIIs" or PortfolioConstants.ListedFunds)
            .Select(t => TaxInputs.Symbol(t.Ticker)).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal))
        {
            try { kinds[symbol] = await fundKinds.ReadKindAsync(TaxInputs.Symbol(BrapiSymbols.Canonical(symbol)), ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { kinds[symbol] = null; }
        }
        return kinds;
    }

    private static TaxReport WithDocuments(PortfolioSnapshot basis, TaxReport report, string? selection) =>
        report.Year is 2025 or 2026 && selection != "off"
            ? report with { ReconciliationTemplate = TaxReconciliation.Template(basis, report.Year, report.AsOf) }
            : report;

    public async Task<TaxReport?> ReadAsync(string uid, int? year, string? selection, CancellationToken ct)
    {
        var today = Today();
        if (year is < 1900 || year > today.Year) return null;
        var basis = await CurrentAsync(uid, ct);
        var period = year ?? today.Year - 1;
        var inputs = period is 2025 or 2026
            ? await taxes.ReadTaxInputsAsync(uid, basis.Coverage!.ImportEpoch, ct) : null;
        return WithDocuments(basis, TaxReport.Build(basis, uid, period, today, inputs, releases,
            inputs == null ? null : await KindsAsync(basis, ct)), selection);
    }

    public async Task<TaxReport?> SaveAsync(string uid, TaxUpdate update, string? selection, CancellationToken ct)
    {
        var today = Today();
        if (update.Year is not (2025 or 2026) || update.Year > today.Year || update.Inputs == null) return null;
        var basis = await CurrentAsync(uid, ct);
        if (update.Revision != basis.Coverage!.Revision)
            throw new PortfolioConflictException("A carteira mudou. Atualize os dados.");
        update.Inputs.Validate(basis, today);
        var report = TaxReport.Build(basis, uid, update.Year, today,
            update.Inputs with { Version = checked(update.Inputs.Version + 1) }, releases, await KindsAsync(basis, ct));
        var result = WithDocuments(basis, report, selection);
        await taxes.SaveTaxInputsAsync(uid, basis.Coverage, update.Inputs, ct);
        return result;
    }

    public async Task<TaxReport> ReconcileAsync(string uid, TaxFile15 file, string? selection, CancellationToken ct)
    {
        var today = Today();
        var basis = await CurrentAsync(uid, ct);
        var inputs = await taxes.ReadTaxInputsAsync(uid, basis.Coverage!.ImportEpoch, ct);
        return TaxReconciliation.Build(basis, uid, file, today, selection, inputs, releases, await KindsAsync(basis, ct));
    }
}
