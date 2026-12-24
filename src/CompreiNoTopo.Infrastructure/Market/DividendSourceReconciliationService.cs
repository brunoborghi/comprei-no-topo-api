using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market;

public sealed class DividendSourceReconciliationService(
    ISharedMarketRepository sharedRepo,
    IDividendMarketProbe probes,
    MarketProxyService marketProxy) : IDividendSourceReconciliationService
{
    public const int EventCap = 250;
    public const int StatusCodesNeedConfirm = 409;
    private static readonly HashSet<string> WinningSources = new(StringComparer.OrdinalIgnoreCase)
    {
        "b3", "yahoo", "brapi", "cvm"
    };

    internal TimeSpan ProbeBudget { get; init; } = TimeSpan.FromSeconds(8);
    internal TimeSpan TotalBudget { get; init; } = TimeSpan.FromSeconds(15);
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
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
            return value with { Source = source, Status = normalized, ElapsedMs = ms, Error = null,
                Truncated = truncated, Events = value.Events.Take(EventCap).ToList() };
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

    public async Task<DividendReconciliationPreview> PreviewAsync(
        string ticker, string chosenSource, string author, CancellationToken ct)
    {
        var diagnosis = await DiagnoseAsync(ticker, ct);
        if (diagnosis.CacheStatus is not ("ok" or "empty"))
            throw new DividendReconciliationException("Cache indisponível. Nenhuma alteração aplicada.", 503);
        var preview = BuildPreview(diagnosis, chosenSource);
        if (preview.ExceedsEventCap || preview.UnreplacedExits.Count > 0) return preview;
        var id = Guid.NewGuid().ToString("N");
        preview = preview with { Version = id, ExpiresAt = Clock().AddMinutes(5),
            BaseRevision = diagnosis.Cache?.Revision ?? diagnosis.Cache?.UpdatedAt ?? "absent" };
        await sharedRepo.StageDividendAsync(new(preview, Author(author), diagnosis.Cache), ct);
        return preview;
    }

    private static string Author(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) throw new DividendReconciliationException("Administrador obrigatório.", 403);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())));
    }

    public async Task<DividendReconciliationConfirmResult> ConfirmAsync(
        string ticker, string chosenSource, string author, string version, string key, CancellationToken ct)
    {
        if (!Guid.TryParseExact(version, "N", out _) || !PortfolioAttempt.Valid(key))
            throw new DividendReconciliationException("Gere uma prévia válida antes de confirmar.", 409);
        var clean = NormalizeTicker(ticker);
        var result = await sharedRepo.PublishDividendAsync(clean, chosenSource, Author(author), version, key, Clock, ct);
        marketProxy.InvalidateCorporateEventsMemoryCache(clean);
        return result with { MemoryInvalidated = true };
    }

    public static DividendReconciliationPreview BuildPreview(
        DividendSourceDiagnosisPayload diagnosis,
        string chosenSource)
    {
        var sourceKey = (chosenSource ?? string.Empty).Trim().ToLowerInvariant();
        if (!WinningSources.Contains(sourceKey))
        {
            throw new DividendReconciliationException("Fonte vencedora inválida. Use b3, yahoo, brapi ou cvm.");
        }

        var probe = diagnosis.Sources.FirstOrDefault(s =>
            s.Source.Equals(sourceKey, StringComparison.OrdinalIgnoreCase));
        if (probe is null || !probe.Applicable)
        {
            throw new DividendReconciliationException("A fonte escolhida não se aplica a este ticker.");
        }

        if (!string.Equals(probe.Status, "ok", StringComparison.OrdinalIgnoreCase) || probe.EventCount == 0)
        {
            throw new DividendReconciliationException("Fonte falha, vazia ou sem eventos não pode vencer.");
        }

        var existing = diagnosis.Cache?.Events ?? [];
        var incoming = probe.Events;
        if (probe.Truncated || incoming.Count != probe.EventCount || incoming.Count > EventCap ||
            !incoming.Any(e => IsCash(e.Kind)) || incoming.Any(e => e.Ticker != diagnosis.Ticker ||
                !DateOnly.TryParseExact(e.ExDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            throw new DividendReconciliationException("Cobertura parcial ou inválida.", 409);
        var windowStart = ComputeWindowStart(incoming);
        var windowEnd = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var inside = incoming.Where(e => IsCash(e.Kind) && InOpenWindow(e.ExDate, windowStart, windowEnd)).ToList();
        if (inside.Count == 0) throw new DividendReconciliationException("Sem eventos na janela.");
        var proposed = existing.Where(e => !IsCash(e.Kind) || !InOpenWindow(e.ExDate, windowStart, windowEnd))
            .Concat(inside).OrderByDescending(e => e.ExDate, StringComparer.Ordinal).ToList();

        var proposedIds = proposed.Select(EventKey).ToHashSet(StringComparer.Ordinal);
        var existingIds = existing.Select(EventKey).ToHashSet(StringComparer.Ordinal);
        var kept = proposed.Where(e => existingIds.Contains(EventKey(e))).ToList();
        var removed = existing.Where(e => !proposedIds.Contains(EventKey(e))).ToList();
        // Each new payment can replace at most one removed payment of the same kind.
        static string Bucket(ServerCorporateEvent e) => e.Kind + ":" + e.ExDate[..7];
        var replacements = inside.Where(e => !existingIds.Contains(EventKey(e)))
            .DistinctBy(EventKey).GroupBy(Bucket).ToDictionary(g => g.Key, g => g.Count());
        var unreplaced = removed.GroupBy(Bucket)
            .SelectMany(g => g.Skip(replacements.GetValueOrDefault(g.Key))).ToList();

        return new DividendReconciliationPreview(
            Ticker: diagnosis.Ticker,
            ChosenSource: sourceKey,
            WindowStart: windowStart,
            WindowEnd: windowEnd,
            ProposedEvents: proposed,
            KeptEvents: kept,
            RemovedEvents: removed,
            UnreplacedExits: unreplaced,
            ExceedsEventCap: proposed.Count > EventCap,
            ProposedCount: proposed.Count);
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

    private static string ComputeWindowStart(IReadOnlyList<ServerCorporateEvent> incoming)
    {
        DateOnly? first = null;
        foreach (var ev in incoming)
        {
            if (!IsCash(ev.Kind)) continue;
            if (!DateOnly.TryParseExact(ev.ExDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exDate))
            {
                continue;
            }

            first = first is null || exDate < first ? exDate : first;
        }

        var start = (first ?? DateOnly.FromDateTime(DateTime.UtcNow)).AddDays(-3);
        return start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static bool InOpenWindow(string exDate, string windowStart, string windowEnd) =>
        string.CompareOrdinal(exDate, windowStart) >= 0 && string.CompareOrdinal(exDate, windowEnd) <= 0;

    private static bool IsCash(string kind) =>
        kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
        kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);

    private static string EventKey(ServerCorporateEvent ev) => System.Text.Json.JsonSerializer.Serialize(ev);
}
