using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.Abstractions;

// Probe contract lives next to the reconciliation service so diagnosis stays read-only.

public sealed class DividendReconciliationException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public interface IDividendMarketProbe
{
    Task<DividendSourceProbeResult> ProbeB3Async(string ticker, CancellationToken ct);
    Task<DividendSourceProbeResult> ProbeYahooAsync(string ticker, CancellationToken ct);
    Task<DividendSourceProbeResult> ProbeBrapiAsync(string ticker, CancellationToken ct);
    Task<DividendSourceProbeResult> ProbeCvmAsync(string ticker, CancellationToken ct);
    DividendSourceProbeResult ProbeDump(string ticker);
}

public interface IDividendSourceReconciliationService
{
    Task<DividendSourceDiagnosisPayload> DiagnoseAsync(string ticker, CancellationToken ct);
}

public interface IOfficialDividendCacheSyncService
{
    /// False when no source answered about the ticker. onB3Refusal receives why the answer of B3 was not stored, also when
    /// brapi had already answered and nothing is pending.
    Task<bool> SyncTickerAsync(string ticker, CancellationToken ct, JobPublication? publication = null, Action<string>? onB3Refusal = null);
    Task<bool> HasAdminChoiceAsync(string ticker, CancellationToken ct);
}
