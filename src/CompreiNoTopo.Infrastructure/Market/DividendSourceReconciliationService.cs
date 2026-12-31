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

    /// What of brapi's answer may enter a history, and how it differs from what has to stay. In a settled history only what
    /// came after its last payment enters. In any other, an amount nobody could check gives way to the one of another source.
    internal static (List<ServerCorporateEvent> Events, IReadOnlyList<DividendDivergence> Divergences) Admit(
        IReadOnlyList<ServerCorporateEvent> stored, IReadOnlyList<ServerCorporateEvent> others, IReadOnlyList<ServerCorporateEvent> brapi, bool settled)
    {
        var differences = new List<DividendDivergence>();
        if (!settled)
        {
            var rivals = stored.Concat(others).Where(e => IsCash(e) && e.Source != "brapi").ToList();
            return (brapi.Where(e =>
            {
                if (e.Marks?.Contains(EventMarks.RawRateUnchecked) != true || Nearest(e, rivals) is not { } rival) return true;
                Compare(rival, e);
                return false;
            }).ToList(), differences);
        }
        var kept = stored.Where(IsCash).OrderBy(e => e.ExDate, StringComparer.Ordinal).ToList();
        var answer = brapi.Where(IsCash).ToList();
        if (kept.Count == 0 || answer.Count == 0) return (brapi.ToList(), differences);
        var last = Of(kept[^1].ExDate).AddDays(Days);
        // Before the oldest event of either, one of them has nothing to say.
        var first = Math.Max(Of(kept[0].ExDate).DayNumber, answer.Min(e => Of(e.ExDate).DayNumber)) - Days;
        var free = answer.Where(e => Of(e.ExDate) <= last && Of(e.ExDate).DayNumber >= first).ToList();
        foreach (var e in kept.Where(e => Of(e.ExDate).DayNumber >= first))
        {
            var match = Nearest(e, free);
            if (match is not null) free.Remove(match);
            Compare(e, match);
        }
        foreach (var e in free) Compare(null, e);
        return (brapi.Where(e => !IsCash(e) || Of(e.ExDate) > last).ToList(),
            [.. differences.OrderBy(d => d.ExDate, StringComparer.Ordinal).Take(EventCap)]);

        void Compare(ServerCorporateEvent? own, ServerCorporateEvent? theirs)
        {
            var reason = own is null ? "only_brapi" : theirs is null ? "only_stored"
                : Math.Abs(own.AmountPerShare!.Value - theirs.AmountPerShare!.Value) > 0.02 * Math.Abs(own.AmountPerShare.Value) ? "amount"
                : Day(own.PaymentDate) is { } paid && Day(theirs.PaymentDate) is { } told && Math.Abs(paid.DayNumber - told.DayNumber) > Days ? "payment" : null;
            if (reason != null) differences.Add(new((own ?? theirs)!.ExDate, (own ?? theirs)!.Kind, reason, own?.Source, own?.AmountPerShare, theirs?.AmountPerShare,
                own?.PaymentDate, theirs?.PaymentDate));
        }
        static bool IsCash(ServerCorporateEvent e) => e.Kind is "dividend" or "jcp" && e.AmountPerShare is > 0 && Day(e.ExDate) is not null;
        static DateOnly? Day(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", out var day) ? day : null;
        static DateOnly Of(string text) => Day(text)!.Value;
        static ServerCorporateEvent? Nearest(ServerCorporateEvent e, List<ServerCorporateEvent> among) =>
            among.Where(o => Math.Abs(Of(o.ExDate).DayNumber - Of(e.ExDate).DayNumber) <= Days)
                .OrderBy(o => o.Kind != e.Kind).ThenBy(o => Math.Abs(o.AmountPerShare!.Value - e.AmountPerShare!.Value))
                .ThenBy(o => o.PaymentDate != e.PaymentDate).FirstOrDefault();
    }

    private const int Days = 5;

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
