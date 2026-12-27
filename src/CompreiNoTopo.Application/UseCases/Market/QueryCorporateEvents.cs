using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Market;

public sealed record CorporateEventsPage(Dictionary<string, List<ServerCorporateEvent>> EventsByTicker,
    int TickersCount, int TotalEvents, string Range, bool BrapiTokenConfigured,
    bool DadosDeMercadoConfigured, int LoadedDumpsCount, string FetchedAt);

public sealed class QueryCorporateEvents(IMarketDiscovery market, IMarketIntelligence intelligence, TimeProvider clock)
{
    public async Task<CorporateEventsPage> ExecuteAsync(string[] list, string cleanRange, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(6);
        var tasks = list.Select(async t =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var remote = await market.ReadEventsAsync(t, cleanRange, ct);
                var dumpEvs = intelligence.GetCorporateEventsForTicker(t);
                if (dumpEvs.Count == 0) return (Ticker: t, Events: remote);
                var merged = new Dictionary<string, ServerCorporateEvent>(StringComparer.OrdinalIgnoreCase);
                foreach (var ev in remote) merged[$"{ev.Kind}:{ev.ExDate}"] = ev;
                foreach (var dev in dumpEvs) merged[$"{dev.Kind}:{dev.ExDate}"] = dev;
                return (Ticker: t, Events: merged.Values.OrderByDescending(e => e.ExDate, StringComparer.Ordinal).ToList());
            }
            finally
            {
                gate.Release();
            }
        });
        var settled = await Task.WhenAll(tasks);

        var eventsByTicker = new Dictionary<string, List<ServerCorporateEvent>>(StringComparer.OrdinalIgnoreCase);
        var totalEvents = 0;
        foreach (var item in settled)
        {
            eventsByTicker[item.Ticker] = item.Events;
            totalEvents += item.Events.Count;
        }
        return new(eventsByTicker, list.Length, totalEvents, cleanRange, market.IsBrapiTokenConfigured,
            intelligence.IsConfigured, intelligence.LoadedDumpsCount, clock.GetUtcNow().ToString("O"));
    }
}
