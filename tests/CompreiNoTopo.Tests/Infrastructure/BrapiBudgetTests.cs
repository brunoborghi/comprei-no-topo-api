using System.Net.Http.Headers;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Market.Brapi;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The contracted plan: a ceiling for the day, and the uses that stop first when the month is nearly spent.
public sealed class BrapiBudgetTests : IDisposable
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.UtcNow);
    private readonly List<MemoryCache> _caches = [];

    public void Dispose() => _caches.ForEach(c => c.Dispose());

    private BrapiBudget Instance(InMemorySharedMarketRepository? repo = null, Func<string?>? daily = null, string? concurrency = null)
    {
        var cache = new MemoryCache(new MemoryCacheOptions());
        _caches.Add(cache);
        return new(cache, repo, daily, concurrency: () => concurrency, monthly: () => null);
    }

    private static HttpResponseHeaders Headers(long limit, long remaining, string? reset = "3600")
    {
        var headers = new HttpResponseMessage().Headers;
        headers.Add("RateLimit-Limit", $"{limit}");
        headers.Add("RateLimit-Remaining", $"{remaining}");
        if (reset is not null) headers.Add("RateLimit-Reset", reset);
        return headers;
    }

    private static BrapiMonth Month(long remaining, double resetInHours = 24) =>
        new(remaining, 500_000, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(resetInHours));

    [Fact]
    public async Task WithNothingConfiguredTheContractedPlanIsTheLimit()
    {
        var repo = new InMemorySharedMarketRepository { Spend = new(Today, 11_998, 5_999) };
        var budget = Instance(repo);
        Assert.Equal(200, budget.Reconcile);
        Assert.True(await budget.SpendAsync(BrapiUse.Quote, default));
        Assert.False(await budget.SpendAsync(BrapiUse.Quote, default)); // the share of prices
        Assert.True(await budget.SpendAsync(BrapiUse.Events, default));
        Assert.False(await budget.SpendAsync(BrapiUse.Events, default)); // the day
        Assert.Equal(new(Today, 12_000, 6_000) { Budget = 12_000 }, repo.Spend);
        Assert.Equal(12_000, (await budget.ReadAsync(true, default)).DailyLimit);
    }

    [Theory]
    [InlineData(50_000, true, true, true)]
    [InlineData(49_999, true, true, false)]
    [InlineData(15_000, true, true, false)]
    [InlineData(14_999, true, false, false)]
    [InlineData(0, true, false, false)]
    public async Task TheUsesStopInOrderWhenTheMonthIsNearlySpent(long remaining, bool essential, bool history, bool detail)
    {
        // Known from the store, by an instance that has asked nothing yet.
        async Task<bool> Spends(BrapiUse use) => await Instance(new() { Spend = new(Today, 10, 0) { Month = Month(remaining) } }).SpendAsync(use, default);
        Assert.Equal(essential, await Spends(BrapiUse.Quote));
        Assert.Equal(essential, await Spends(BrapiUse.Events));
        Assert.Equal(history, await Spends(BrapiUse.History));
        Assert.Equal(history, await Spends(BrapiUse.Profile));
        Assert.Equal(detail, await Spends(BrapiUse.Detail));
    }

    [Fact]
    public async Task ACutUseDoesNotCloseTheOthersAndTheRenewalReopensIt()
    {
        var repo = new InMemorySharedMarketRepository { Spend = new(Today, 10, 0) { Month = Month(100) } };
        var budget = Instance(repo);
        Assert.False(await budget.SpendAsync(BrapiUse.Detail, default));
        Assert.True(budget.Closed(BrapiUse.Detail));
        Assert.False(budget.Closed(BrapiUse.Events));
        Assert.True(await budget.SpendAsync(BrapiUse.Events, default));
        repo.Spend = repo.Spend! with { Month = Month(100, resetInHours: -0.01) };
        Assert.True(await Instance(repo).SpendAsync(BrapiUse.Detail, default));
    }

    [Fact]
    public async Task WhatAnAnswerSaysOfTheMonthIsStoredWithTheNextRequestAndSurvivesTheDay()
    {
        var repo = new InMemorySharedMarketRepository { Spend = new(Today.AddDays(-1), 900, 1) { Month = Month(400_000) } };
        var budget = Instance(repo);
        budget.Observe(Headers(500_000, 399_000));
        Assert.True(await budget.SpendAsync(BrapiUse.Events, default));
        Assert.Equal((1, 399_000), (repo.Spend!.Sent, repo.Spend.Month!.Remaining));
        Assert.InRange(repo.Spend.Month.Reset!.Value - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(60));
        // An instance that knows something older does not put it back.
        var newest = repo.Spend.Month;
        Assert.Equal(newest, BrapiSpend.Next(repo.Spend, Today, false, 30, 5, BrapiUse.Events, Month(450_000))!.Month);
    }

    [Fact]
    public async Task ALimitOfAShorterWindowSaysNothingOfTheMonth()
    {
        var budget = Instance();
        budget.Observe(Headers(20, 0));
        Assert.False(budget.Closed(BrapiUse.Detail));
        Assert.Null((await budget.ReadAsync(true, default)).MonthRemaining);
    }

    [Theory]
    [InlineData("1893456000", "2030-01-01T00:00:00.0000000Z")] // an instant, not a wait
    [InlineData("amanhã", null)]
    [InlineData(null, null)]
    public async Task TheRenewalIsReadAsAWaitOrAnInstant(string? reset, string? expected)
    {
        var budget = Instance();
        budget.Observe(Headers(500_000, 10, reset));
        Assert.Equal(expected, (await budget.ReadAsync(true, default)).MonthReset);
        Assert.True(budget.Closed(BrapiUse.Detail));
    }

    [Fact]
    public async Task TheUsageTellsZeroFromUnknownAndShowsThePause()
    {
        var repo = new InMemorySharedMarketRepository { Spend = new(Today.AddDays(-1), 40, 3) };
        var budget = Instance(repo);
        var usage = await budget.ReadAsync(true, default);
        Assert.Equal((0, null, null), (usage.Sent, usage.MonthRemaining, usage.PausedUntil)); // a new day, nothing sent yet
        budget.Pause(true, new(TimeSpan.FromHours(2)));
        repo.SpendFails = true;
        usage = await budget.ReadAsync(true, default);
        Assert.Null(usage.Sent);
        Assert.Null(usage.Day);
        Assert.InRange(DateTimeOffset.Parse(usage.PausedUntil!) - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(119), TimeSpan.FromMinutes(120));
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData(null, 8)]
    [InlineData("0", 1)]
    public async Task OnlyTheConfiguredNumberOfRequestsIsInFlight(string? configured, int expected)
    {
        var budget = Instance(concurrency: configured);
        var held = new List<IDisposable>();
        for (var i = 0; i < expected; i++) held.Add(await budget.EnterAsync(default));
        var waiting = budget.EnterAsync(default);
        Assert.False(waiting.IsCompleted);
        held[0].Dispose();
        held[0].Dispose(); // releasing twice does not open a second place
        using (await waiting) Assert.False(budget.EnterAsync(default).IsCompleted);
    }

    [Fact]
    public void TheStoredCountGoesAndComesBackAndTheOldDocumentIsStillRead()
    {
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var spend = new BrapiSpend(Today, 7, 2) { Month = new(123, 500_000, at, at.AddDays(3)) };
        Assert.Equal(spend, FirestoreSharedMarketRepository.ParseBrapiSpend(FirestoreSharedMarketRepository.BrapiSpendPayload(spend)));
        Assert.Equal(new(Today, 7, 2), FirestoreSharedMarketRepository.ParseBrapiSpend(new Dictionary<string, object>
        { ["day"] = Today.ToString("yyyy-MM-dd"), ["sent"] = 7L, ["quotes"] = 2L }));
        Assert.Null(FirestoreSharedMarketRepository.ParseBrapiSpend(null));
    }
}
