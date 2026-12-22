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

    public async Task<DividendSourceDiagnosisPayload> DiagnoseAsync(string ticker, CancellationToken ct)
    {
        var clean = NormalizeTicker(ticker);
        var cacheTask = sharedRepo.GetCorporateEventsCacheDocumentAsync(clean, ct);
        var b3Task = probes.ProbeB3Async(clean, ct);
        var yahooTask = probes.ProbeYahooAsync(clean, ct);
        var brapiTask = probes.ProbeBrapiAsync(clean, ct);
        var cvmTask = probes.ProbeCvmAsync(clean, ct);
        await Task.WhenAll(cacheTask, b3Task, yahooTask, brapiTask, cvmTask);

        return new DividendSourceDiagnosisPayload(
            Ticker: clean,
            Sources: [b3Task.Result, yahooTask.Result, brapiTask.Result, cvmTask.Result],
            Dump: probes.ProbeDump(clean),
            Cache: cacheTask.Result);
    }

    public async Task<DividendReconciliationPreview> PreviewAsync(
        string ticker,
        string chosenSource,
        CancellationToken ct)
    {
        var diagnosis = await DiagnoseAsync(ticker, ct);
        return BuildPreview(diagnosis, chosenSource);
    }

    public async Task<DividendReconciliationConfirmResult> ConfirmAsync(
        string ticker,
        string chosenSource,
        string? adminEmail,
        bool acceptEventCap,
        CancellationToken ct)
    {
        var diagnosis = await DiagnoseAsync(ticker, ct);
        var preview = BuildPreview(diagnosis, chosenSource);
        if (preview.ExceedsEventCap && !acceptEventCap)
        {
            throw new DividendReconciliationException(
                $"O merge proposto tem {preview.ProposedCount} eventos e ultrapassa o teto de {EventCap}. Confirme o aviso para gravar.",
                StatusCodesNeedConfirm);
        }

        var chosenAt = DateTimeOffset.UtcNow.ToString("O");
        await sharedRepo.ReplaceCorporateEventsCacheDocumentAsync(
            diagnosis.Ticker,
            preview.ProposedEvents,
            new CorporateEventsCacheWriteMeta(preview.ChosenSource, adminEmail, chosenAt),
            ct);
        marketProxy.InvalidateCorporateEventsMemoryCache(diagnosis.Ticker);

        var cache = await sharedRepo.GetCorporateEventsCacheDocumentAsync(diagnosis.Ticker, ct)
            ?? new CorporateEventsCacheDocument(
                diagnosis.Ticker,
                preview.ProposedEvents,
                chosenAt,
                preview.ChosenSource,
                adminEmail,
                chosenAt);

        return new DividendReconciliationConfirmResult(preview, cache, MemoryInvalidated: true);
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
        var proposed = MarketProxyService.MergeOfficialDividendHistory(diagnosis.Ticker, existing, incoming);
        var windowStart = ComputeWindowStart(incoming);
        var windowEnd = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var proposedIds = proposed.Select(EventKey).ToHashSet(StringComparer.Ordinal);
        var existingIds = existing.Select(EventKey).ToHashSet(StringComparer.Ordinal);
        var kept = proposed.Where(e => existingIds.Contains(EventKey(e))).ToList();
        var removed = existing.Where(e => !proposedIds.Contains(EventKey(e))).ToList();
        var incomingMonths = incoming
            .Where(e => IsCash(e.Kind) && e.ExDate.Length >= 7)
            .Select(e => e.ExDate[..7])
            .ToHashSet(StringComparer.Ordinal);
        var unreplaced = removed
            .Where(e => IsCash(e.Kind) && InOpenWindow(e.ExDate, windowStart, windowEnd))
            .Where(e => e.ExDate.Length < 7 || !incomingMonths.Contains(e.ExDate[..7]))
            .ToList();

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
        string.CompareOrdinal(exDate, windowStart) >= 0;

    private static bool IsCash(string kind) =>
        kind.Equals("dividend", StringComparison.OrdinalIgnoreCase) ||
        kind.Equals("jcp", StringComparison.OrdinalIgnoreCase);

    private static string EventKey(ServerCorporateEvent ev)
    {
        var amt = ev.AmountPerShare.HasValue
            ? Math.Round(ev.AmountPerShare.Value, 4).ToString("F4", CultureInfo.InvariantCulture)
            : "0";
        return $"{ev.Kind}|{ev.ExDate}|{ev.PaymentDate}|{amt}|{ev.Source}";
    }
}
