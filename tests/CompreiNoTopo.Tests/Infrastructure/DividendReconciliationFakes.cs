using System.Collections.Concurrent;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Services;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Tests.Infrastructure;

// The collections write in batches at the same time, and the real store takes that: this one has to as well.
internal sealed class InMemorySharedMarketRepository : ISharedMarketRepository
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CorporateEventsCacheDocument> _docs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, double>> _monthly = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyDictionary<string, double>?> GetCachedMonthlyClosesAsync(string ticker, TimeSpan maxAge, CancellationToken ct) =>
        Task.FromResult(_monthly.GetValueOrDefault(ticker));

    public Task SaveCachedMonthlyClosesAsync(string ticker, IReadOnlyDictionary<string, double> monthly, CancellationToken ct)
    {
        _monthly[ticker] = monthly;
        return Task.CompletedTask;
    }

    public ConcurrentDictionary<string, IReadOnlyDictionary<string, double>> BrapiMonthly { get; } = [];

    public Task<bool> SaveBrapiMonthlyClosesAsync(string ticker, IReadOnlyDictionary<string, double> monthly, CancellationToken ct)
    {
        BrapiMonthly[ticker] = monthly;
        return Task.FromResult(true);
    }

    public ConcurrentDictionary<string, DailyCloses> Daily { get; } = [];
    public List<string[]> DailyReads { get; } = [];
    public List<string[]> DailyWrites { get; } = [];

    public Task<IReadOnlyDictionary<string, DailyCloses>> GetDailyClosesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct)
    {
        lock (DailyReads) DailyReads.Add([.. symbols]);
        return Task.FromResult<IReadOnlyDictionary<string, DailyCloses>>(
            symbols.Where(Daily.ContainsKey).ToDictionary(s => s, s => Daily[s]));
    }

    public Task SaveDailyClosesAsync(IReadOnlyCollection<DailyCloses> documents, CancellationToken ct)
    {
        if (documents.Count > 0) lock (DailyWrites) DailyWrites.Add([.. documents.Select(d => d.Symbol).Order()]);
        foreach (var document in documents) Daily[document.Symbol] = document;
        return Task.CompletedTask;
    }

    public Task<CorporateEventsCacheDocument?> ReadDividendBaseAsync(string ticker, CancellationToken ct) =>
        GetCorporateEventsCacheDocumentAsync(ticker, ct);

    public Task PublishOfficialEventsAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events, string? revision,
        CorporateEventsCacheWriteMeta? meta, CancellationToken ct, JobPublication? publication = null)
    {
        if (publication != null) throw new InvalidOperationException("Use o emulador para testar reservas.");
        if (Peek(ticker)?.Revision != revision) throw new InvalidOperationException("Revisão divergente.");
        return SaveCachedCorporateEventsAsync(ticker, events, ct, meta);
    }

    public bool IsConfigured => true;
    private int _saveCount, _snapshotWrites;
    public int SaveCount => _saveCount;
    public int SnapshotWrites => _snapshotWrites;

    public void Seed(CorporateEventsCacheDocument document) =>
        _docs[document.Ticker] = document;

    public CorporateEventsCacheDocument? Peek(string ticker) =>
        _docs.TryGetValue(ticker, out var doc) ? doc : null;

    public SharedMarketSnapshot? Snapshot { get; set; }
    public SharedMarketSnapshot? LastWrite { get; private set; }

    public Task<SharedMarketSnapshot?> GetSnapshotAsync(string snapshotKey, CancellationToken ct) =>
        Task.FromResult(Snapshot?.SnapshotKey == snapshotKey ? Snapshot : null);

    public Task<IReadOnlyList<SharedMarketSnapshot>> ListSnapshotsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SharedMarketSnapshot>>([]);

    public Task SaveSnapshotAsync(SharedMarketSnapshot snapshot, CancellationToken ct)
    {
        Interlocked.Increment(ref _snapshotWrites);
        LastWrite = snapshot;
        return Task.CompletedTask;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SharedList> _lists = new(StringComparer.Ordinal);
    public Task<SharedList?> GetSharedListAsync(string name, CancellationToken ct) => Task.FromResult(_lists.GetValueOrDefault(name));
    public Task SaveSharedListAsync(string name, SharedList list, CancellationToken ct)
    {
        _lists[name] = list;
        return Task.CompletedTask;
    }

    public List<SharedCatalogEntry> CatalogWrites { get; } = [];
    public Task UpsertCatalogEntryAsync(SharedCatalogEntry entry, CancellationToken ct)
    {
        lock (CatalogWrites) CatalogWrites.Add(entry);
        return Task.CompletedTask;
    }

    public Task<List<ServerCorporateEvent>?> GetCachedCorporateEventsAsync(
        string ticker,
        TimeSpan maxAge,
        CancellationToken ct)
    {
        if (!_docs.TryGetValue(ticker, out var document)) return Task.FromResult<List<ServerCorporateEvent>?>(null);
        if (CorporateEventsCachePolicy.IsExpired(document.UpdatedAt, maxAge, DateTimeOffset.UtcNow))
        {
            return Task.FromResult<List<ServerCorporateEvent>?>(null);
        }

        return Task.FromResult<List<ServerCorporateEvent>?>(document.Events.ToList());
    }

    public Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct) =>
        SaveCachedCorporateEventsAsync(ticker, events, ct, meta: null);

    private int _documentReads;
    public int DocumentReads => _documentReads;

    public Task<CorporateEventsCacheDocument?> GetCorporateEventsCacheDocumentAsync(string ticker, CancellationToken ct)
    {
        Interlocked.Increment(ref _documentReads);
        return Task.FromResult(_docs.TryGetValue(ticker, out var document) ? document : null);
    }

    public Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta)
    {
        Interlocked.Increment(ref _saveCount);
        Write(ticker, events, meta);
        return Task.CompletedTask;
    }

    private void Write(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CorporateEventsCacheWriteMeta? meta)
    {
        var clean = ticker.Trim().ToUpperInvariant();
        _docs.TryGetValue(clean, out var previous);
        _docs[clean] = new CorporateEventsCacheDocument(
            clean,
            events.ToList(),
            DateTimeOffset.UtcNow.ToString("O"),
            meta is null ? previous?.ChosenSource : meta.ChosenSource,
            meta is null ? previous?.ChosenBy : meta.ChosenBy,
            meta is null ? previous?.ChosenAt : meta.ChosenAt, CoveredFrom: previous?.CoveredFrom)
        { Sources = previous?.Sources, BrapiDividends = previous?.BrapiDividends, Restatement = previous?.Restatement, Divergences = previous?.Divergences };
    }

    public List<string[]> DivergenceReads { get; } = [];
    public Exception? DivergenceFailure { get; set; }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DividendDivergence>>> GetDividendDivergencesAsync(IReadOnlyCollection<string> tickers, CancellationToken ct)
    {
        lock (DivergenceReads) DivergenceReads.Add([.. tickers]);
        if (DivergenceFailure is { } failure) throw failure;
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<DividendDivergence>>>(
            tickers.Where(t => Peek(t) is not null).ToDictionary(t => t, t => Peek(t)!.Divergences ?? []));
    }

    public Task SaveDividendDivergencesAsync(string ticker, IReadOnlyList<DividendDivergence> divergences, CancellationToken ct)
    {
        lock (_docs) _docs[ticker] = Peek(ticker)! with { Divergences = divergences };
        return Task.CompletedTask;
    }

    public Task SaveCorporateEventSourcesAsync(string ticker, IReadOnlyDictionary<string, SourceCollection> sources,
        string? brapiDividends, CancellationToken ct)
    {
        lock (_docs)
        {
            var previous = Peek(ticker) ?? new CorporateEventsCacheDocument(ticker, [], null, null, null, null);
            var merged = new Dictionary<string, SourceCollection>(previous.Sources ?? new Dictionary<string, SourceCollection>());
            foreach (var (source, state) in sources)
            {
                var before = merged.GetValueOrDefault(source) ?? new();
                merged[source] = new(state.AnsweredAt ?? before.AnsweredAt, state.FailedAt ?? before.FailedAt, state.Answer ?? before.Answer);
            }
            _docs[ticker] = previous with { Sources = merged, BrapiDividends = brapiDividends ?? previous.BrapiDividends };
        }
        return Task.CompletedTask;
    }

    public BrapiSpend? Spend { get; set; }
    public int SpendCalls { get; private set; }
    public bool SpendFails { get; set; }

    public Task<BrapiSpend?> GetBrapiSpendAsync(CancellationToken ct) =>
        SpendFails ? throw new InvalidOperationException("Contador indisponível.") : Task.FromResult(Spend);

    public Task<bool> TrySpendBrapiAsync(DateOnly today, bool quote, int daily, int quoteDaily, CancellationToken ct,
        BrapiUse? use = null, BrapiMonth? seen = null, BrapiPending? pending = null)
    {
        lock (_docs)
        {
            SpendCalls++;
            if (SpendFails) throw new InvalidOperationException("Contador indisponível.");
            var ledger = BrapiLedger.Open(Spend, today, daily, pending, seen);
            Keep(ledger);
            (var counted, Spend) = ledger.Spend(quote, daily, quoteDaily, use, DateTimeOffset.UtcNow);
            return Task.FromResult(counted);
        }
    }

    public SortedDictionary<string, BrapiUsageDay> SpendDays { get; } = new(StringComparer.Ordinal);

    private void Keep(BrapiLedger ledger)
    {
        if (ledger.Ended is { } ended) SpendDays[ended.Day.ToString("yyyy-MM-dd")] = BrapiLedger.Day(ended, DateTimeOffset.UtcNow);
    }

    public Task RecordBrapiAsync(DateOnly today, int daily, BrapiPending pending, BrapiMonth? seen, CancellationToken ct)
    {
        lock (_docs)
        {
            if (SpendFails) throw new InvalidOperationException("Contador indisponível.");
            var ledger = BrapiLedger.Open(Spend, today, daily, pending, seen);
            Keep(ledger);
            Spend = ledger.Current;
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<BrapiUsageDay>> ListBrapiDaysAsync(DateOnly from, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BrapiUsageDay>>([.. SpendDays.Values.Where(d => string.CompareOrdinal(d.Day, from.ToString("yyyy-MM-dd")) >= 0)]);

    public Task SaveCorporateEventHistoryAsync(string ticker, IReadOnlyList<ServerCorporateEvent> events,
        DateOnly? coveredFrom, CancellationToken ct, int? restatement = null)
    {
        Interlocked.Increment(ref _saveCount);
        Write(ticker, events, null);
        if (restatement is { } version) _docs[ticker.Trim().ToUpperInvariant()] = _docs[ticker.Trim().ToUpperInvariant()] with
        { Restatement = version };
        if (coveredFrom is { } from) _docs[ticker.Trim().ToUpperInvariant()] = _docs[ticker.Trim().ToUpperInvariant()] with
        { CoveredFrom = from.ToString("yyyy-MM-dd") };
        return Task.CompletedTask;
    }
}

internal sealed class FakeDividendMarketProbe : IDividendMarketProbe
{
    public DividendSourceProbeResult B3 { get; set; } = Empty("b3");
    public DividendSourceProbeResult Yahoo { get; set; } = Empty("yahoo");
    public DividendSourceProbeResult Brapi { get; set; } = Empty("brapi");
    public DividendSourceProbeResult Cvm { get; set; } = Empty("cvm", applicable: false, status: "not_applicable");
    public DividendSourceProbeResult Dump { get; set; } = Empty("dump");
    public Func<CancellationToken, Task<DividendSourceProbeResult>>? Slow { get; init; }
    public int ProbeCalls { get; private set; }

    public Task<DividendSourceProbeResult> ProbeB3Async(string ticker, CancellationToken ct)
    {
        ProbeCalls++;
        return Slow?.Invoke(ct) ?? Task.FromResult(B3);
    }

    public Task<DividendSourceProbeResult> ProbeYahooAsync(string ticker, CancellationToken ct)
    {
        ProbeCalls++;
        return Task.FromResult(Yahoo);
    }

    public Task<DividendSourceProbeResult> ProbeBrapiAsync(string ticker, CancellationToken ct)
    {
        ProbeCalls++;
        return Task.FromResult(Brapi);
    }

    public Task<DividendSourceProbeResult> ProbeCvmAsync(string ticker, CancellationToken ct)
    {
        ProbeCalls++;
        return Task.FromResult(Cvm);
    }

    public DividendSourceProbeResult ProbeDump(string ticker) => Dump;

    public static DividendSourceProbeResult Empty(
        string source,
        bool applicable = true,
        string status = "empty") =>
        new(source, status, 12, 0, 0, null, null, null, [], applicable);

    public static DividendSourceProbeResult Ok(string source, IReadOnlyList<ServerCorporateEvent> events, int elapsedMs = 40) =>
        CompreiNoTopo.Infrastructure.Market.B3OfficialMarketDataService.BuildProbe(
            source, "ok", DateTimeOffset.UtcNow.AddMilliseconds(-elapsedMs), events, null);
}

internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
}

internal sealed class DelayHandler(TimeSpan delay) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("[]")
        };
    }
}

internal sealed class StaticJsonHandler(string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json)
        });
}
