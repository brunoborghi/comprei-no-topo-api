using System.Globalization;
using System.Net.Http.Headers;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Caching;
using Microsoft.Extensions.Caching.Memory;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// How much of the contracted quota may leave: the ceiling of the day, the share of prices in it, the cut by
/// what is left of the month, the pause after a refusal and the requests in flight.
public sealed class BrapiBudget
{
    // A ceiling that is there and cannot be read falls to the free plan, never to the contracted one.
    // The catalog of the settings does the same with the variables of the deploy.
    private const int SafeDaily = 30, SafeQuotes = 5, SafeReconcile = 10;
    private const int PlanMonth = 500_000, PlanConcurrency = 8;

    // After a refusal the store is asked again at this interval, which is also when the refusals since then are stored.
    private static readonly TimeSpan AskAgain = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StoreLimit = TimeSpan.FromSeconds(3);

    private const string ClosedAllKey = "brapi:closed:all";
    private const string ClosedQuotesKey = "brapi:closed:quotes";
    private const string CountDownKey = "brapi:count:down";

    private readonly IMemoryCache _cache;
    private readonly ISharedMarketRepository? _repository;
    private readonly Func<string, int> _setting;
    private readonly Func<string?>? _daily, _quotes, _reconcile, _concurrency, _monthly;
    private readonly Places _places;
    private readonly SemaphoreSlim _spending = new(1, 1);
    private BrapiSpend? _local;
    private volatile BrapiMonth? _seen;
    private readonly Lock _noting = new();
    private BrapiPending _pending = BrapiPending.None;

    /// The numbers come from the settings at each use. A function given takes the place of its setting.
    public BrapiBudget(IMemoryCache cache, ISharedMarketRepository? repository = null, Func<string?>? daily = null,
        Func<string?>? quotes = null, Func<string?>? reconcile = null, Func<string?>? concurrency = null, Func<string?>? monthly = null,
        ISettings? settings = null)
    {
        _cache = cache;
        _repository = repository;
        (_daily, _quotes, _reconcile, _concurrency, _monthly) = (daily, quotes, reconcile, concurrency, monthly);
        if (settings is not null) _setting = settings.Int;
        else _setting = new SettingsView(StoredSettings.Empty, SettingsSource.Env, Environment.GetEnvironmentVariable).Int;
        _places = new(Concurrency);
    }

    private int Daily => _daily is null ? _setting("brapi.dailyBudget") : Limit(_daily(), SafeDaily);
    private int Quotes => _quotes is null ? _setting("brapi.quoteDailyBudget") : Limit(_quotes(), SafeQuotes);
    private int Monthly => _monthly is null ? _setting("brapi.monthlyQuota") : Limit(_monthly(), PlanMonth);
    private int Concurrency => _concurrency is null ? _setting("brapi.maxConcurrency") : Math.Max(1, Limit(_concurrency(), PlanConcurrency));

    /// Symbols in one request.
    public int BatchSize => _setting("brapi.batchSize");

    internal static int Limit(string? raw, int fallback) =>
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) ? limit : fallback;

    /// Tickers that may ask for dividends in one reconcile.
    public int Reconcile => _reconcile is null ? _setting("brapi.reconcileBudget") : Limit(_reconcile(), SafeReconcile);

    private static string PauseKey(bool authorized) => authorized ? "brapi:paused:token" : "brapi:paused:open";

    public bool Paused(bool authorized) => _cache.TryGetValue(PauseKey(authorized), out _);

    /// The pause of the key is stored at once: during it nothing leaves, and this process may end before it does.
    internal async Task PauseAsync(bool authorized, RetryConditionHeaderValue? retryAfter, CancellationToken ct)
    {
        Pause(authorized, retryAfter);
        if (!authorized || _repository is not { IsConfigured: true }) return;
        var pending = Take();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(StoreLimit);
            await _repository.RecordBrapiAsync(Today, Daily, pending, _seen, limit.Token);
        }
        catch (Exception)
        {
            Note(pending);
        }
    }

    internal void Pause(bool authorized, RetryConditionHeaderValue? retryAfter)
    {
        var wait = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromMinutes(15);
        if (wait < TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
        if (wait > TimeSpan.FromHours(24)) wait = TimeSpan.FromHours(24);
        var now = DateTimeOffset.UtcNow;
        _cache.Store(PauseKey(authorized), now + wait, wait);
        if (authorized) Note(BrapiPending.None with { PausedFrom = now, PausedUntil = now + wait });
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    /// A request that was ready to leave and did not. It is stored with the next write.
    internal void Refuse(BrapiUse use) => Note(BrapiPending.None with
    { Refused = new Dictionary<DateOnly, BrapiUseCount> { [Today] = default(BrapiUseCount).Add(use) } });

    private void Note(BrapiPending more)
    {
        lock (_noting) _pending = _pending.Add(more);
    }

    private BrapiPending Take()
    {
        lock (_noting)
        {
            var taken = _pending;
            _pending = BrapiPending.None;
            return taken;
        }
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
        // A refusal holds for the ceilings it was given under: another number asks again.
        bool Refused(string key) => _cache.TryGetValue(key, out Ceilings? under) && under == new Ceilings(Today, Daily, Quotes);
        return Paused(true) || _cache.TryGetValue(CountDownKey, out _) || Refused(ClosedAllKey) || Refused(ClosedKey(use)) ||
            _seen?.Allows(use, DateTimeOffset.UtcNow) == false;
    }

    private sealed record Ceilings(DateOnly Day, int Daily, int Quotes);

    /// Counts the request before it leaves, in the store every instance shares. Without the count there is
    /// no request. One at a time, so that this process does not compete with itself for the document. Never throws.
    internal async Task<bool> SpendAsync(BrapiUse use, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StoreLimit);
        var entered = false;
        BrapiPending? pending = null;
        try
        {
            await _spending.WaitAsync(limit.Token);
            entered = true;
            if (Closed(use))
            {
                Refuse(use);
                return false;
            }
            var quote = use == BrapiUse.Quote;
            var under = new Ceilings(Today, Daily, Quotes);
            var (today, daily, quoteDaily) = under;
            pending = Take();
            bool counted;
            if (_repository is { IsConfigured: true })
                counted = await _repository.TrySpendBrapiAsync(today, quote, daily, quoteDaily, limit.Token, use, _seen, pending);
            else
            {
                (counted, _local) = BrapiLedger.Open(_local, today, daily, pending, _seen).Spend(quote, daily, quoteDaily, use, DateTimeOffset.UtcNow);
            }
            // A price refused may only mean that its share is over, and the month may be renewed during the day.
            if (!counted) _cache.Store(ClosedKey(use), under, AskAgain);
            return counted;
        }
        catch (Exception)
        {
            if (pending is not null) Note(pending);
            if (!ct.IsCancellationRequested) Refuse(use);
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
        _places.Resize(Concurrency);
        await _places.Free.WaitAsync(ct);
        return new Slot(this);
    }

    private sealed class Slot(BrapiBudget budget) : IDisposable
    {
        private BrapiBudget? _held = budget;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _held, null) is not { } held) return;
            held._places.Resize(held.Concurrency);
            held._places.Release();
        }
    }

    /// The number changes with requests in flight, which keep their place. With fewer places, the ones that end give theirs up.
    private sealed class Places(int limit)
    {
        private readonly Lock _turn = new();
        private int _limit = limit, _excess;
        public SemaphoreSlim Free { get; } = new(limit);

        public void Resize(int limit)
        {
            lock (_turn)
            {
                _excess += _limit - limit;
                _limit = limit;
                while (_excess > 0 && Free.Wait(0)) _excess--;
                if (_excess >= 0) return;
                Free.Release(-_excess);
                _excess = 0;
            }
        }

        public void Release()
        {
            lock (_turn)
            {
                if (_excess > 0) _excess--;
                else Free.Release();
            }
        }
    }

    /// Keeps what an answer to a request with the key says about the quota. It is stored with the next request.
    /// A limit below the contracted quota is of a shorter window, and says nothing about the month.
    internal void Observe(HttpResponseHeaders headers)
    {
        long? Number(string name) => headers.TryGetValues(name, out var values) &&
            long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        if (Number("RateLimit-Limit") is not { } limit || limit < Monthly || Number("RateLimit-Remaining") is not { } remaining) return;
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
            known ? spend?.Day >= today ? spend.Sent : 0 : null, Daily, month?.Remaining, month?.Limit,
            month?.Reset?.UtcDateTime.ToString("O"),
            _cache.TryGetValue(PauseKey(true), out DateTimeOffset until) ? until.UtcDateTime.ToString("O") : null);
    }

    internal async Task<BrapiUsageHistory> ReadHistoryAsync(int days, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = today.AddDays(1 - days);
        var spend = _local;
        IReadOnlyList<BrapiUsageDay> past = [];
        if (_repository is { IsConfigured: true })
        {
            try
            {
                // The count before the days: one that ends between the two reads is in both, not in none.
                spend = await _repository.GetBrapiSpendAsync(ct);
                past = await _repository.ListBrapiDaysAsync(from, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { return new([], null, _seen); }
        }
        BrapiPending pending;
        lock (_noting) pending = _pending;
        // What the next write would store. A day that is over and has no request after it is still in the count.
        var (current, ended) = BrapiLedger.Open(spend, today, Daily, pending, _seen);
        var last = BrapiLedger.Day(current, now);
        IEnumerable<BrapiUsageDay> before = ended is null || ended.Day < from ? past : past.Append(BrapiLedger.Day(ended, now));
        return new([.. before.Where(d => string.CompareOrdinal(d.Day, last.Day) < 0).DistinctBy(d => d.Day).OrderBy(d => d.Day, StringComparer.Ordinal)
            .TakeLast(days - 1), last], last, current.Month);
    }
}
