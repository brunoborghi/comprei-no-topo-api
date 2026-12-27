using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class DividendSourceReconciliationService(
    ISharedMarketRepository sharedRepo,
    IDividendMarketProbe probes) : IDividendSourceReconciliationService
{
    public const int EventCap = 250;
    internal TimeSpan ProbeBudget { get; init; } = TimeSpan.FromSeconds(8);
    internal TimeSpan TotalBudget { get; init; } = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim slots = new(6);

    public async Task<DividendSourceDiagnosisPayload> DiagnoseAsync(string ticker, CancellationToken ct)
    {
        var clean = NormalizeTicker(ticker);
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TotalBudget);
        async Task<(T? Data, string Status, int Ms)> Measure<T>(Func<CancellationToken, Task<T>> read)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
            timeout.CancelAfter(ProbeBudget);
            var token = timeout.Token;
            try
            {
                await slots.WaitAsync(token);
                var pending = Task.Run(async () =>
                {
                    try { token.ThrowIfCancellationRequested(); return await read(token); }
                    finally { slots.Release(); }
                });
                _ = pending.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                var value = await pending.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                return (value, value == null ? "empty" : "ok", (int)watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                return (default, ex is OperationCanceledException or TimeoutException ? "timeout" : "unavailable",
                    (int)watch.ElapsedMilliseconds);
            }
        }

        async Task<DividendSourceProbeResult> Probe(string source, Func<CancellationToken, Task<DividendSourceProbeResult>> read)
        {
            var (value, status, ms) = await Measure(read);
            if (value == null) return new(source, status, ms, 0, 0, null, null, null, []);
            var truncated = value.EventCount > EventCap || value.Events.Count > EventCap || value.Truncated;
            var normalized = value.Status switch
            {
                "ok" when value.Events.Count == 0 => "empty",
                "ok" when value.Events.Count != value.EventCount || truncated => "partial",
                "ok" or "empty" or "timeout" or "not_applicable" => value.Status,
                _ => "unavailable"
            };
            return value with
            {
                Source = source,
                Status = normalized,
                ElapsedMs = ms,
                Error = null,
                Truncated = truncated,
                Events = value.Events.Take(EventCap).ToList()
            };
        }

        var cache = Measure(token => sharedRepo.ReadDividendBaseAsync(clean, token));
        var providers = await Task.WhenAll(
            Probe("b3", token => probes.ProbeB3Async(clean, token)),
            Probe("yahoo", token => probes.ProbeYahooAsync(clean, token)),
            Probe("brapi", token => probes.ProbeBrapiAsync(clean, token)),
            Probe("cvm", token => probes.ProbeCvmAsync(clean, token)),
            Probe("dump", _ => Task.FromResult(probes.ProbeDump(clean))));
        var (document, cacheStatus, elapsed) = await cache;
        ct.ThrowIfCancellationRequested();
        return new(clean, providers[..4], providers[4], document, cacheStatus, elapsed);
    }

    private static string NormalizeTicker(string ticker)
    {
        var clean = ticker.Trim().ToUpperInvariant().Replace(".SA", "", StringComparison.OrdinalIgnoreCase);
        if (!MarketProxyService.IsSafeSymbol(clean) ||
            MarketProxyService.IsNonExchangeTicker(clean) ||
            !MarketProxyService.IsBrazilianExchangeTicker(clean))
        {
            throw new DividendReconciliationException("Informe um ticker listado brasileiro.");
        }

        return clean;
    }
}
