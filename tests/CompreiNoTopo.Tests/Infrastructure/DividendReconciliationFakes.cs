using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Services;
using CompreiNoTopo.Domain.Entities;

namespace CompreiNoTopo.Tests.Infrastructure;

internal sealed class InMemorySharedMarketRepository : ISharedMarketRepository
{
    internal readonly Dictionary<string, Dictionary<DateOnly,double>> Daily = [];
    public Task<IReadOnlyDictionary<DateOnly,double>> ReadDailyClosesAsync(string symbol, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<DateOnly,double>>(Daily.TryGetValue(symbol,out var saved)
            ? new Dictionary<DateOnly,double>(saved) : new Dictionary<DateOnly,double>());
    public Task AppendDailyClosesAsync(string symbol, IReadOnlyDictionary<DateOnly,double> closes, CancellationToken ct)
    {
        if (!Daily.TryGetValue(symbol,out var saved)) Daily[symbol] = saved = [];
        foreach (var (day,value) in closes) saved.TryAdd(day,value);
        return Task.CompletedTask;
    }
    private readonly Dictionary<string, CorporateEventsCacheDocument> _docs = new(StringComparer.OrdinalIgnoreCase);

    public bool IsConfigured => true;
    internal readonly Dictionary<string, DividendReview> Reviews = [];
    public Task StageDividendAsync(DividendReview review, CancellationToken ct)
    {
        Reviews.Add(review.Preview.Version!, review);
        return Task.CompletedTask;
    }
    public async Task<DividendReconciliationConfirmResult> PublishDividendAsync(string ticker, string source, string actor,
        string version, string key, Func<DateTimeOffset> clock, CancellationToken ct)
    {
        if (!Reviews.TryGetValue(version, out var review)) throw new DividendReconciliationException("Prévia ausente.", 409);
        var result = review.Validate(ticker, source, actor, version, key, Peek(ticker)?.UpdatedAt ?? "absent", clock());
        if (!result.Replayed)
        {
            await ReplaceCorporateEventsCacheDocumentAsync(ticker, result.Cache.Events, new(source, actor, result.Cache.ChosenAt), ct);
            Reviews[version] = review with { Key = key, AppliedAt = result.Cache.ChosenAt };
        }
        return result;
    }
    public int SaveCount { get; private set; }
    public int ReplaceCount { get; private set; }

    public void Seed(CorporateEventsCacheDocument document) =>
        _docs[document.Ticker] = document;

    public CorporateEventsCacheDocument? Peek(string ticker) =>
        _docs.TryGetValue(ticker, out var doc) ? doc : null;

    public Task<SharedMarketSnapshot?> GetSnapshotAsync(string snapshotKey, CancellationToken ct) =>
        Task.FromResult<SharedMarketSnapshot?>(null);

    public Task<IReadOnlyList<SharedMarketSnapshot>> ListSnapshotsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SharedMarketSnapshot>>([]);

    public Task SaveSnapshotAsync(SharedMarketSnapshot snapshot, CancellationToken ct) => Task.CompletedTask;

    public Task UpsertCatalogEntryAsync(SharedCatalogEntry entry, CancellationToken ct) => Task.CompletedTask;

    public Task<SystemConfigSnapshot?> GetSystemConfigAsync(CancellationToken ct) =>
        Task.FromResult<SystemConfigSnapshot?>(null);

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

    public Task<CorporateEventsCacheDocument?> GetCorporateEventsCacheDocumentAsync(string ticker, CancellationToken ct) =>
        Task.FromResult(_docs.TryGetValue(ticker, out var document) ? document : null);

    public Task SaveCachedCorporateEventsAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CancellationToken ct,
        CorporateEventsCacheWriteMeta? meta)
    {
        SaveCount++;
        Write(ticker, events, meta);
        return Task.CompletedTask;
    }

    public Task ReplaceCorporateEventsCacheDocumentAsync(
        string ticker,
        IReadOnlyList<ServerCorporateEvent> events,
        CorporateEventsCacheWriteMeta? meta,
        CancellationToken ct)
    {
        ReplaceCount++;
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
            meta is null ? previous?.ChosenAt : meta.ChosenAt);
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
