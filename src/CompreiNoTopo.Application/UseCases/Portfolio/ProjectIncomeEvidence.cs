using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed record StockPaymentResponse(string Ticker, string Date, double NetBrl);
public sealed record IncomeEvidenceResponse(
    string? Version, string Parent, DateOnly Through, InstrumentObservation[] Instruments,
    IEnumerable<InstrumentChange> Transitions, IEnumerable<string> Review,
    IncomeEvidence[] Evidence, long? Revision, TwrPrivateRelease.PaymentHistory? PaymentHistory,
    StockPaymentResponse[] StockPayments, IncomeContribution[] Contributions,
    IEnumerable<LiquidationBreakdown> Liquidations, string? ConfiguredPriceVersion,
    string? ConfiguredMonthVersion, string? EquityVersion, List<GrossMonth>? EstimatedGrossMonths)
{
    public bool ManagementOnly => true;
}

/// Projeção gerencial sem acesso à leitura ou à escrita do livro.
public sealed class ProjectIncomeEvidence(
    Func<InstrumentRelease?> release,
    Func<CancellationToken, Task<IReadOnlyDictionary<DateOnly, double>>> dailySales,
    TimeProvider clock, PortfolioReleases? releases = null)
{
    private readonly PortfolioReleases _releases = releases ?? PortfolioReleases.Empty;

    public InstrumentRelease? Archive => release();

    public async Task<IncomeEvidenceResponse> ExecuteAsync(
        InstrumentRelease archive, PortfolioSnapshot snapshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var through = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var tickers = snapshot.Transactions.Select(t => t.Ticker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var evidence = archive.Project(snapshot.Transactions, through);
        var rates = await dailySales(ct);
        ct.ThrowIfCancellationRequested();
        var instruments = archive.Observations.Where(o => tickers.Contains(o.Symbol)).ToArray();
        var isins = instruments.SelectMany(o => o.Identities).Select(i => i[1]).ToHashSet();
        var report = snapshot.ConsolidatedSummary?.Returns;
        return new IncomeEvidenceResponse(
            _releases.Versions.Instruments, archive.Parent, archive.Through, instruments,
            archive.Transitions.Where(t => tickers.Contains(t.Last[1]) || tickers.Contains(t.First[1])).ToArray(),
            archive.Blocked.Where(k => isins.Contains(k.Split('/')[0])).ToArray(), evidence,
            snapshot.Coverage?.Revision, _releases.Personal?.VerifiedHistory(snapshot.OwnerId, snapshot.Transactions,
                snapshot.CorporateEventOverrides, evidence, _releases.Equities?.Domestic ?? []),
            (_releases.Personal?.VerifiedStocks(snapshot.OwnerId, snapshot.Transactions.ToArray()) ?? [])
                .GroupBy(e => new { e.Ticker, e.Date })
                .Select(g => new StockPaymentResponse(g.Key.Ticker, g.Key.Date, g.Sum(e => e.NetTotalBrl))).ToArray(),
            IncomeContribution.Calculate(evidence, report, rates),
            evidence.Select(LiquidationBreakdown.From).OfType<LiquidationBreakdown>().ToArray(),
            _releases.Versions.Prices, _releases.Versions.Months, _releases.Versions.Equities,
            _releases.Equities?.Estimate(evidence, report, rates));
    }

    public async Task<IncomeEvidenceResponse?> OptionalAsync(PortfolioSnapshot snapshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (Archive is not { } archive) return null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            return await ExecuteAsync(archive, snapshot, budget.Token);
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is IOException or InvalidDataException or System.Text.Json.JsonException or
                HttpRequestException or TimeoutException or OperationCanceledException)
        {
            // The portfolio remains usable. No fallback to another revision or a second book read.
            return null;
        }
    }
}
