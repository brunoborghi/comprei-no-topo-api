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
    Task<DividendReconciliationPreview> PreviewAsync(string ticker, string chosenSource, string author, CancellationToken ct);
    Task<DividendReconciliationConfirmResult> ConfirmAsync(
        string ticker,
        string chosenSource,
        string author, string version, string key,
        CancellationToken ct);
}

public interface IOfficialDividendCacheSyncService
{
    Task<bool> SyncTickerAsync(string ticker, CancellationToken ct);
    Task<bool> HasAdminChoiceAsync(string ticker, CancellationToken ct);
}

public sealed record DividendReview(DividendReconciliationPreview Preview, string Author,
    CorporateEventsCacheDocument? Before, string? Key = null, string? AppliedAt = null)
{
    public DividendReconciliationConfirmResult Validate(string ticker, string source, string actor,
        string version, string key, string revision, DateTimeOffset now)
    {
        if (actor != Author) throw new DividendReconciliationException("Prévia de outra conta.", 403);
        if (Preview.Version != version || Preview.Ticker != ticker || Preview.ChosenSource != source ||
            Preview.ExceedsEventCap || Preview.UnreplacedExits.Count != 0 ||
            (Key != null ? Key != key : Preview.ExpiresAt == null || Preview.ExpiresAt <= now || Preview.BaseRevision != revision))
            throw new DividendReconciliationException("Prévia vencida, incompleta ou alterada. Gere outra prévia.", 409);
        var stamp = AppliedAt ?? now.ToString("O");
        return new(Preview, new(ticker, Preview.ProposedEvents, stamp, source, actor, stamp), false, Key != null);
    }
}
