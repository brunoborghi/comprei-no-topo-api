using CompreiNoTopo.Infrastructure.Caching;
using System.Text.Json;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Intelligence;

public sealed partial class DadosDeMercadoService
{
    private readonly FirestoreInvestorFlowStore? _flowStore;
    private readonly B3InvestorFlow? _bdi;
    private readonly ILogger<DadosDeMercadoService>? _logger;
    private readonly SemaphoreSlim _flowLock = new(1, 1);
    private const string HistoryKey = "ddm:flow:history";

    internal static List<InvestorFlowPoint> ParseFlow(IEnumerable<JsonElement> records)
    {
        List<InvestorFlowPoint> parsed = [];
        foreach (var row in records)
        {
            var date = NormalizeIsoDate(PickString(row, "date", "data", "reference_date"));
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", out var day) ||
                day > DateOnly.FromDateTime(DateTime.UtcNow) ||
                PickDouble(row, "foreigners", "foreign", "foreign_investors", "estrangeiro", "foreign_mn") is not double foreign ||
                PickDouble(row, "institutional", "institucional", "institutional_mn") is not double institutional ||
                PickDouble(row, "individuals", "individual", "pessoa_fisica", "pf", "individual_mn") is not double individual ||
                PickDouble(row, "other", "others", "outros", "others_mn") is not double other) continue;
            // The four-field contract groups all remaining profiles into others.
            foreach (var name in new[] { "financial_institutions", "companies", "clubs" })
                other += PickDouble(row, name) ?? 0;
            if (double.IsFinite(foreign) && double.IsFinite(institutional) &&
                double.IsFinite(individual) && double.IsFinite(other))
                parsed.Add(new(date!, foreign, institutional, individual, other));
        }
        return parsed.Distinct().GroupBy(p => p.Date).Where(g => g.Count() == 1)
            .Select(g => g.First()).OrderBy(p => p.Date, StringComparer.Ordinal).TakeLast(2520).ToList();
    }

    private void CacheHistory(FlowHistory history)
    {
        _cache.Store(HistoryKey, history, TimeSpan.FromMinutes(5));
        if (history.Sessions.Count > 0 && !history.Retained)
            _cache.Store(HistoryKey + ":last", history, TimeSpan.FromDays(2));
    }

    private async Task<FlowHistory> ReadHistoryAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(HistoryKey, out FlowHistory? cached) && cached != null) return cached;
        await _flowLock.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(HistoryKey, out cached) && cached != null) return cached;
            FlowHistory history = new();
            if (_flowStore?.IsConfigured == true)
            {
                try { history = await _flowStore.ReadAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger?.LogWarning(ex, "Falha ao recuperar o histórico de fluxo B3.");
                }
            }
            if (_flowStore?.IsConfigured == true && history.Sessions.Count == 0 &&
                _cache.TryGetValue(HistoryKey + ":last", out FlowHistory? prior) && prior != null)
                history = new FlowHistory
                {
                    Sessions = prior.Sessions,
                    MissingSessions = prior.MissingSessions,
                    UpdatedAt = prior.UpdatedAt,
                    Retained = true
                };
            if (history.Sessions.Count == 0 && _dumpFlowSeries.Count > 0)
                history = history.Merge("dump", _dumpFlowSeries, _flowCollectedAt);
            if (history.Sessions.Count == 0 && IsConfigured && !Disabled("flow"))
            {
                var rows = await FetchDadosApiAsync<List<JsonElement>>("/investors", ct);
                ct.ThrowIfCancellationRequested();
                history = history.Merge("dadosdemercado_api", ParseFlow(rows ?? []), DateTimeOffset.UtcNow.ToString("O"));
            }
            CacheHistory(history);
            return history;
        }
        finally { _flowLock.Release(); }
    }

    public async Task<InvestorFlowPayload> GetInvestorFlowAsync(string range, CancellationToken ct)
    {
        var history = await ReadHistoryAsync(ct);
        var clean = range is "30d" or "5y" ? range : "12m";
        if (history.Sessions.Count == 0)
            return FlowWindow("unavailable", clean, DateTimeOffset.UtcNow.ToString("O"), []);
        var window = FlowWindow("unavailable", clean, history.UpdatedAt,
            history.Sessions.Select(p => p.Point()).ToList(), history.MissingSessions);
        var origins = history.Sessions.TakeLast(window.SessionCount).Select(p => p.Source).Distinct().ToArray();
        var source = origins.Length switch { 0 => "unavailable", 1 => origins[0], _ => "mixed" };
        var stale = !DateOnly.TryParseExact(history.Latest, "yyyy-MM-dd", out var last) ||
            last < DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-7);
        return window with { Source = source, Retained = history.Retained || stale };
    }

    public async Task<FlowHistory> SyncInvestorFlowAsync(CancellationToken ct, JobPublication? publication = null)
    {
        if (_flowStore?.IsConfigured != true || Disabled("flow")) throw new InvalidOperationException("Fluxo ou Firestore indisponível.");
        var started = DateTimeOffset.UtcNow;
        var previous = await _flowStore.ReadAsync(ct);
        if (publication is { Completed: true }) return previous;
        var source = "b3_bdi";
        List<InvestorFlowPoint> points = [];
        if (_bdi != null)
        {
            try
            {
                var today = DateOnly.FromDateTime(started.ToOffset(TimeSpan.FromHours(-3)).DateTime);
                points = await _bdi.FetchAsync(today, previous.Latest, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger?.LogWarning(ex, "Falha ao consultar a participação de investidores no boletim da B3.");
            }
        }
        if (points.Count == 0 && IsConfigured)
        {
            source = "dadosdemercado_api";
            points = ParseFlow(await FetchDadosApiAsync<List<JsonElement>>("/investors", ct) ?? []);
        }
        return await PublishAsync(source, points, started, ct, publication);
    }

    private async Task<FlowHistory> PublishAsync(string source, List<InvestorFlowPoint> points,
        DateTimeOffset started, CancellationToken ct, JobPublication? publication = null)
    {
        await _flowLock.WaitAsync(ct);
        try
        {
            var history = await _flowStore!.SaveAsync(source, points, started, ct, publication);
            if (publication?.Lease.Rehearsal != true) CacheHistory(history);
            return history;
        }
        finally { _flowLock.Release(); }
    }
}
