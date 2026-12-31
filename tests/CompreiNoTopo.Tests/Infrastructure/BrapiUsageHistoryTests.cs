using System.Net;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Settings;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Settings;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The numbers of brapi come from the settings at each use, and each UTC day keeps what was sent and refused.
public sealed class BrapiUsageHistoryTests : IDisposable
{
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly MemorySettingsStore _store = new();
    private readonly ManualClock _clock = new();
    private readonly Dictionary<string, string> _env = [];
    private readonly ISettings _settings;
    private readonly InMemorySharedMarketRepository _repo = new();

    public BrapiUsageHistoryTests() =>
        _settings = new PlatformSettings(_store, _env.GetValueOrDefault, _clock, NullLogger<PlatformSettings>.Instance);

    public void Dispose() => _cache.Dispose();

    private BrapiBudget Budget(ISettings? settings = null) => new(_cache, _repo, settings: settings ?? _settings);

    private async Task Set(params (string Key, int Value)[] values)
    {
        await _settings.RefreshAsync(default);
        foreach (var (key, value) in values) _store.Set(key, (decimal)value);
        _clock.Now += TimeSpan.FromMinutes(1);
        await _settings.RefreshAsync(default);
    }

    private static BrapiSpend Fresh(DateOnly day) => BrapiLedger.Open(null, day, 30).Current;
    private static DateTimeOffset At(DateOnly day, int hour, int minute = 0) => new(day.ToDateTime(new(hour, minute)), TimeSpan.Zero);

    [Fact]
    public async Task ACeilingChangedOnThePlatformHoldsForTheNextRequest()
    {
        _repo.Spend = Fresh(Today) with { Sent = 5000 };
        var budget = Budget();
        Assert.True(await budget.SpendAsync(BrapiUse.Events, default));
        await Set(("brapi.dailyBudget", 4000), ("brapi.quoteDailyBudget", 3000));
        Assert.False(await budget.SpendAsync(BrapiUse.Events, default));
        Assert.True(budget.Closed(BrapiUse.Quote));
        // The refusal does not outlive the ceiling it was given under.
        await Set(("brapi.dailyBudget", 6000));
        Assert.False(budget.Closed(BrapiUse.Events));
        Assert.True(await budget.SpendAsync(BrapiUse.Events, default));
        Assert.Equal((5002, 6000), (_repo.Spend!.Sent, _repo.Spend.Budget));
    }

    [Fact]
    public async Task TheShareOfPricesTheReconcileAndTheMonthComeFromThePlatform()
    {
        await Set(("brapi.quoteDailyBudget", 5), ("brapi.reconcileBudget", 17), ("brapi.monthlyQuota", 1000));
        var budget = Budget();
        for (var i = 0; i < 5; i++) Assert.True(await budget.SpendAsync(BrapiUse.Quote, default));
        Assert.False(await budget.SpendAsync(BrapiUse.Quote, default));
        Assert.True(await budget.SpendAsync(BrapiUse.History, default));
        Assert.Equal(17, budget.Reconcile);
        // Read at each answer, not when the process began.
        static System.Net.Http.Headers.HttpResponseHeaders Month(long limit)
        {
            var headers = new HttpResponseMessage().Headers;
            headers.Add("RateLimit-Limit", $"{limit}");
            headers.Add("RateLimit-Remaining", "900");
            return headers;
        }
        budget.Observe(Month(999));
        Assert.Null((await budget.ReadAsync(true, default)).MonthRemaining);
        budget.Observe(Month(1000));
        Assert.Equal(900, (await budget.ReadAsync(true, default)).MonthRemaining);
        await Set(("brapi.monthlyQuota", 2000));
        budget.Observe(Month(1500));
        Assert.Equal(1000, (await budget.ReadAsync(true, default)).MonthLimit);
    }

    [Fact]
    public async Task AnUnreadableCeilingFallsToTheFreePlan()
    {
        (_env["BRAPI_DAILY_BUDGET"], _env["BRAPI_QUOTE_DAILY_BUDGET"], _env["BRAPI_RECONCILE_BUDGET"]) = ("12.000", "abc", "-1");
        var budget = Budget(new PlatformSettings(_store, _env.GetValueOrDefault, _clock, NullLogger<PlatformSettings>.Instance));
        Assert.Equal((30, 10), ((await budget.ReadAsync(true, default)).DailyLimit, budget.Reconcile));
        for (var i = 0; i < 5; i++) Assert.True(await budget.SpendAsync(BrapiUse.Quote, default));
        Assert.False(await budget.SpendAsync(BrapiUse.Quote, default));
    }

    [Fact]
    public async Task ChangingTheConcurrencyKeepsTheRequestsInFlight()
    {
        await Set(("brapi.maxConcurrency", 3));
        var budget = Budget();
        IDisposable[] held = [await budget.EnterAsync(default), await budget.EnterAsync(default), await budget.EnterAsync(default)];
        await Set(("brapi.maxConcurrency", 1));
        var waiting = budget.EnterAsync(default);
        held[0].Dispose();
        held[1].Dispose();
        Assert.False(waiting.IsCompleted); // the one still in flight takes the only place
        held[2].Dispose();
        using var only = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        var next = budget.EnterAsync(default);
        Assert.False(next.IsCompleted);
        await Set(("brapi.maxConcurrency", 2));
        // A larger number opens the place for who already waits, at the next request.
        var last = budget.EnterAsync(default);
        using (await next.WaitAsync(TimeSpan.FromSeconds(5))) Assert.False(last.IsCompleted);
        using (await last.WaitAsync(TimeSpan.FromSeconds(5))) Assert.False(budget.EnterAsync(default).IsCompleted);
    }

    private sealed class Net(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request.RequestUri!.Query);
            var answer = new HttpResponseMessage(status) { Content = new StringContent("{\"results\":[]}") };
            if (status == HttpStatusCode.TooManyRequests) answer.Headers.RetryAfter = new(TimeSpan.FromMinutes(1));
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public async Task TheBatchHasTheSizeOfThePlatform()
    {
        var net = new Net();
        var client = new BrapiClient(new StubHttpClientFactory(net), Budget(), () => "test-key");
        string[] five = ["PETR4", "VALE3", "ITUB4", "MXRF11", "HGLG11"];
        await client.QuotesAsync(five, default);
        Assert.Single(net.Asked);
        await Set(("brapi.batchSize", 2));
        await client.QuotesAsync(five, default);
        Assert.Equal(4, net.Asked.Count);
    }

    [Fact]
    public async Task TheTurnOfTheDayKeepsTheDayBeforeWithEachUse()
    {
        var yesterday = Today.AddDays(-1);
        _repo.Spend = Fresh(yesterday) with
        {
            Sent = 9,
            Quotes = 6,
            SentBy = new(6, 1, 1, 1, 0),
            RefusedBy = new(2, 0, 0, 0, 3),
            Budget = 12_000,
            Month = new(400_000, 500_000, At(yesterday, 20))
        };
        var budget = Budget();
        var usage = new QueryBrapiUsage(new BrapiClient(new StubHttpClientFactory(new Net()), budget, () => "test-key"));

        // Nothing was sent today: yesterday is still in the count, and is already shown.
        var before = await usage.ExecuteAsync(30, default);
        Assert.True(await budget.SpendAsync(BrapiUse.History, default));
        var after = await usage.ExecuteAsync(30, default);

        var kept = new BrapiUsageDay($"{yesterday:yyyy-MM-dd}", new(6, 1, 1, 1, 0), new(2, 0, 0, 0, 3), 9, 12_000, 0, 400_000, 500_000);
        Assert.Equal(kept, _repo.SpendDays[kept.Day]);
        Assert.Equal([kept.Day, $"{Today:yyyy-MM-dd}"], before.Days.Select(d => d.Day));
        Assert.Equal((kept, 0), (before.Days[0], before.Today!.Total));
        Assert.Equal((kept, 1, new BrapiUsageByUse(0, 1, 0, 0, 0)), (after.Days[0], after.Today!.Total, after.Today.Sent));
        Assert.Equal((after.Today, "UTC", 400_000L), (after.Days[^1], after.Timezone, after.MonthRemaining));
        Assert.Single((await usage.ExecuteAsync(1, default)).Days);
    }

    [Fact]
    public async Task RefusalsKnownOnlyHereAreShownAndStoredWithTheNextRequest()
    {
        _repo.Spend = Fresh(Today) with { Quotes = 6000, Sent = 6000 };
        var budget = Budget();
        for (var i = 0; i < 3; i++) Assert.False(await budget.SpendAsync(BrapiUse.Quote, default));
        Assert.Equal((1, 1), (_repo.SpendCalls, _repo.Spend!.RefusedBy!.Value.Quote)); // the store is not asked for each one
        Assert.Equal(3, (await budget.ReadHistoryAsync(1, default)).Today!.Refused!.Quote);
        Assert.True(await budget.SpendAsync(BrapiUse.Events, default));
        Assert.Equal(3, _repo.Spend!.RefusedBy!.Value.Quote);
        Assert.Equal(3, (await budget.ReadHistoryAsync(1, default)).Today!.Refused!.Quote); // and not counted twice
    }

    [Fact]
    public async Task ACountThatFailedKeepsWhatWasPending()
    {
        _repo.Spend = Fresh(Today);
        _repo.SpendFails = true;
        var budget = Budget();
        Assert.False(await budget.SpendAsync(BrapiUse.Detail, default));
        var unknown = await budget.ReadHistoryAsync(30, default);
        Assert.Null(unknown.Today);
        Assert.Empty(unknown.Days);
        _repo.SpendFails = false;
        Assert.Equal(1, (await budget.ReadHistoryAsync(30, default)).Today!.Refused!.Detail);
    }

    [Fact]
    public async Task ARefusalOfTheProviderIsStoredAtOnceAsAPause()
    {
        var client = new BrapiClient(new StubHttpClientFactory(new Net(HttpStatusCode.TooManyRequests)), Budget(), () => "test-key");
        await client.QuotesAsync(["PETR4"], default);
        await client.QuotesAsync(["PETR4"], default);
        var until = _repo.Spend!.PausedUntil!.Value;
        Assert.InRange(until - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(61));
        Assert.Equal((1, 1), (_repo.Spend.Sent, (await client.ReadHistoryAsync(1, default)).Today!.Refused!.Quote));
    }

    [Fact]
    public void PausesOfTheInstancesDoNotAddUpAndAPauseIsSharedBetweenTheTwoDays()
    {
        var day = new DateOnly(2026, 3, 10);
        BrapiPending Pause(DateTimeOffset from, DateTimeOffset until) => BrapiPending.None with { PausedFrom = from, PausedUntil = until };
        var one = BrapiLedger.Open(Fresh(day), day, 30, Pause(At(day, 10), At(day, 11))).Current;
        var two = BrapiLedger.Open(one, day, 30, Pause(At(day, 10, 30), At(day, 11, 30))).Current;
        Assert.Equal(30, BrapiLedger.Day(two, At(day, 10, 30)).PausedMinutes); // what is ahead is not counted yet
        Assert.Equal(90, BrapiLedger.Day(two, At(day, 12)).PausedMinutes);

        var late = BrapiLedger.Open(two, day, 30, Pause(At(day, 23), At(day.AddDays(1), 2))).Current;
        var turn = BrapiLedger.Open(late, day.AddDays(1), 30);
        Assert.Equal((150, 120), (BrapiLedger.Day(turn.Ended!, At(day.AddDays(1), 3)).PausedMinutes, BrapiLedger.Day(turn.Current, At(day.AddDays(1), 3)).PausedMinutes));
    }

    [Fact]
    public void ADayBegunByAnOlderVersionHasNoUsesNeverZeros()
    {
        var turn = BrapiLedger.Open(new(new(2026, 3, 10), 7, 2), new(2026, 3, 10), 30);
        var next = turn.Spend(true, 30, 5, BrapiUse.Quote, DateTimeOffset.UnixEpoch).Next;
        Assert.Equal(new("2026-03-10", null, null, 8, 30, null, null, null), BrapiLedger.Day(next, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void TheDocumentsGoAndComeBack()
    {
        var spend = Fresh(new(2026, 3, 10)) with { SentBy = new(1, 2, 3, 4, 5), RefusedBy = new(5, 4, 3, 2, 1), PausedSeconds = 90, PausedUntil = At(new(2026, 3, 10), 9) };
        Assert.Equal(spend, FirestoreSharedMarketRepository.ParseBrapiSpend(FirestoreSharedMarketRepository.BrapiSpendPayload(spend)));
        foreach (var day in new[] { BrapiLedger.Day(spend, At(spend.Day, 12)), new BrapiUsageDay("2026-03-09", null, null, 7, null, null, null, null) })
            Assert.Equal(day, FirestoreSharedMarketRepository.ParseBrapiDay(day.Day, FirestoreSharedMarketRepository.BrapiDayPayload(day)));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealTurnKeepsTheDayOnceAndCutsTheOldestTenAtATime()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-usage-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        FirestoreSharedMarketRepository[] processes = [new(new FirestoreDbFactory(db)), new(new FirestoreDbFactory(db))];
        var day = new DateOnly(2026, 6, 30);
        var days = db.Collection("market/shared/usage/brapi/days");
        var batch = db.StartBatch();
        // The 90 days before the one in the count, and 11 more.
        for (var i = 1; i <= 101; i++) batch.Set(days.Document($"{day.AddDays(-i):yyyy-MM-dd}"), new Dictionary<string, object> { ["total"] = i });
        await batch.CommitAsync();

        Task<bool> Spend(int process, DateOnly today, BrapiUse use) =>
            processes[process].TrySpendBrapiAsync(today, use == BrapiUse.Quote, 12_000, 6_000, default, use);
        Assert.True(await Spend(0, day, BrapiUse.Quote));
        Assert.True(await Spend(1, day, BrapiUse.Events));
        Assert.All(await Task.WhenAll(Spend(0, day.AddDays(1), BrapiUse.Quote), Spend(1, day.AddDays(1), BrapiUse.Quote)), Assert.True);

        var ended = BrapiLedger.Day(Fresh(day) with { Sent = 2, SentBy = new(1, 0, 1, 0, 0), Budget = 12_000 }, DateTimeOffset.UtcNow);
        var kept = await processes[0].ListBrapiDaysAsync(day.AddDays(-2), default);
        Assert.Equal([$"{day.AddDays(-2):yyyy-MM-dd}", $"{day.AddDays(-1):yyyy-MM-dd}", ended.Day], kept.Select(d => d.Day));
        Assert.Equal(ended, kept[^1]);
        Assert.Equal((2, 2), ((await processes[0].GetBrapiSpendAsync(default))!.Sent, (await processes[0].GetBrapiSpendAsync(default))!.Quotes));
        // Twelve were too old. Ten went in this turn, and the rest goes in the next.
        Assert.Equal(92, (await days.GetSnapshotAsync()).Count);
        Assert.True(await Spend(0, day.AddDays(2), BrapiUse.Quote));
        var left = await days.GetSnapshotAsync();
        Assert.Equal((90, $"{day.AddDays(2 - 90):yyyy-MM-dd}"), (left.Count, left.Documents[0].Id));
    }
}
