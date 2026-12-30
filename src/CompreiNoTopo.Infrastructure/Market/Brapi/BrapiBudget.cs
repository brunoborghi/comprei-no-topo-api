using System.Globalization;
using System.Net.Http.Headers;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// How much of the contracted quota may leave: the ceiling of the day, the share of prices in it, the cut by
/// what is left of the month, the pause after a refusal and the requests in flight.
public sealed class BrapiBudget
{
    // The contracted plan: 500,000 requests a month and 16 at a time.
    private const string PlanDaily = "12000", PlanQuotes = "6000", PlanReconcile = "200";
    private const int PlanMonth = 500_000, PlanConcurrency = 8;

    // A ceiling that is there and cannot be read falls to the free plan, never to the contracted one.
    private const int SafeDaily = 30, SafeQuotes = 5, SafeReconcile = 10;

    private const string ClosedAllKey = "brapi:closed:all";
    private const string ClosedQuotesKey = "brapi:closed:quotes";
    private const string CountDownKey = "brapi:count:down";

    private readonly IMemoryCache _cache;
    private readonly ISharedMarketRepository? _repository;
    private readonly Func<string?> _daily;
    private readonly Func<string?> _quotes;
    private readonly Func<string?> _reconcile;
    private readonly int _monthly;
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _spending = new(1, 1);
    private BrapiSpend? _local;
    private volatile BrapiMonth? _seen;

    public BrapiBudget(IMemoryCache cache, ISharedMarketRepository? repository = null, Func<string?>? daily = null,
        Func<string?>? quotes = null, Func<string?>? reconcile = null, Func<string?>? concurrency = null, Func<string?>? monthly = null)
    {
        _cache = cache;
        _repository = repository;
        _daily = daily ?? (() => Setting("BRAPI_DAILY_BUDGET", PlanDaily));
        _quotes = quotes ?? (() => Setting("BRAPI_QUOTE_DAILY_BUDGET", PlanQuotes));
        _reconcile = reconcile ?? (() => Setting("BRAPI_RECONCILE_BUDGET", PlanReconcile));
        _monthly = Limit(monthly is null ? Environment.GetEnvironmentVariable("BRAPI_MONTHLY_QUOTA") : monthly(), PlanMonth);
        var parallel = Math.Max(1, Limit(concurrency is null
            ? Environment.GetEnvironmentVariable("BRAPI_MAX_CONCURRENCY") : concurrency(), PlanConcurrency));
        _slots = new(parallel, parallel);
    }

    private static string? Setting(string name, string plan) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } set ? set : plan;

    internal static int Limit(string? raw, int fallback) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? limit : fallback;

    /// Tickers that may ask for dividends in one reconcile.
    public int Reconcile => Limit(_reconcile(), SafeReconcile);

    private static string PauseKey(bool authorized) => authorized ? "brapi:paused:token" : "brapi:paused:open";

    public bool Paused(bool authorized) => _cache.TryGetValue(PauseKey(authorized), out _);

    internal void Pause(bool authorized, RetryConditionHeaderValue? retryAfter)
    {
        var wait = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMinutes(15);
        if (wait < TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
        if (wait > TimeSpan.FromHours(24)) wait = TimeSpan.FromHours(24);
        _cache.Store(PauseKey(authorized), DateTimeOffset.UtcNow + wait, wait);
    }

    /// Prices close alone and so does each use the month can cut. Only a refusal of dividends, which nothing
    /// but the ceiling of the day refuses, closes them all.
    private static string ClosedKey(BrapiUse use) => use switch
    {
        BrapiUse.Events => ClosedAllKey,
        BrapiUse.Quote => ClosedQuotesKey,
        _ => "brapi:closed:" + use
    };

    /// True when this process already knows that no request with the key can leave now.
    public bool Closed(BrapiUse use)
    {
        bool Today(string key) => _cache.TryGetValue(key, out DateOnly day) && day == DateOnly.FromDateTime(DateTime.UtcNow);
        return Paused(true) || _cache.TryGetValue(CountDownKey, out _) || Today(ClosedAllKey) || Today(ClosedKey(use)) ||
            _seen?.Allows(use, DateTimeOffset.UtcNow) == false;
    }

    /// Counts the request before it leaves, in the store every instance shares. Without the count there is
    /// no request. One at a time, so that this process does not compete with itself for the document. Never throws.
    internal async Task<bool> SpendAsync(BrapiUse use, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        var entered = false;
        try
        {
            await _spending.WaitAsync(limit.Token);
            entered = true;
            if (Closed(use)) return false;
            var quote = use == BrapiUse.Quote;
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var daily = Limit(_daily(), SafeDaily);
            var quoteDaily = Limit(_quotes(), SafeQuotes);
            bool counted;
            if (_repository is { IsConfigured: true })
                counted = await _repository.TrySpendBrapiAsync(today, quote, daily, quoteDaily, limit.Token, use, _seen);
            else
            {
                var next = BrapiSpend.Next(_local, today, quote, daily, quoteDaily, use, _seen, DateTimeOffset.UtcNow);
                counted = next is not null;
                _local = next ?? _local;
            }
            // A price refused may only mean that its share is over, and the month may be renewed during the day.
            if (!counted) _cache.Store(ClosedKey(use), today, TimeSpan.FromHours(use is BrapiUse.Quote or BrapiUse.Events ? 24 : 1));
            return counted;
        }
        catch (Exception)
        {
            if (entered && !ct.IsCancellationRequested) _cache.Store(CountDownKey, true, TimeSpan.FromMinutes(1));
            return false;
        }
        finally
        {
            if (entered) _spending.Release();
        }
    }

    /// The account allows a number of requests at a time, in every instance together.
    internal async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _slots.WaitAsync(ct);
        return new Slot(_slots);
    }

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _held = slots;
        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Release();
    }

    /// Keeps what an answer to a request with the key says about the quota. It is stored with the next request.
    /// A limit below the contracted quota is of a shorter window, and says nothing about the month.
    internal void Observe(HttpResponseHeaders headers)
    {
        long? Number(string name) => headers.TryGetValues(name, out var values) &&
            long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        if (Number("RateLimit-Limit") is not { } limit || limit < _monthly || Number("RateLimit-Remaining") is not { } remaining) return;
        var now = DateTimeOffset.UtcNow;
        // Seconds from now, or an instant when the number is too large to be a wait.
        DateTimeOffset? reset = Number("RateLimit-Reset") switch
        {
            > 0 and < 100_000_000 and var wait => now.AddSeconds(wait),
            >= 100_000_000 and < 100_000_000_000 and var instant => DateTimeOffset.FromUnixTimeSeconds(instant),
            _ => null
        };
        _seen = new(remaining, limit, now, reset);
    }

    internal async Task<BrapiUsage> ReadAsync(bool configured, CancellationToken ct)
    {
        var known = true;
        var spend = _local;
        if (_repository is { IsConfigured: true })
        {
            try { spend = await _repository.GetBrapiSpendAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { known = false; }
        }
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var month = BrapiMonth.Latest(spend?.Month, _seen);
        return new(configured, known ? (spend?.Day > today ? spend.Day : today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            known ? spend?.Day >= today ? spend.Sent : 0 : null, Limit(_daily(), SafeDaily), month?.Remaining, month?.Limit,
            month?.Reset?.UtcDateTime.ToString("O"),
            _cache.TryGetValue(PauseKey(true), out DateTimeOffset until) ? until.UtcDateTime.ToString("O") : null);
    }
}
