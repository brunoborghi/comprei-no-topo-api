using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class PlatformSettingsTests
{
    private sealed class Lines : ILogger<PlatformSettings>
    {
        public List<string> Said { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> text) =>
            Said.Add(text(state, error));
    }

    private readonly ManualClock _clock = new();
    private readonly MemorySettingsStore _store = new();
    private readonly Dictionary<string, string> _env = [];
    private readonly Lines _log = new();

    private ISettings Settings() => new PlatformSettings(_store, _env.GetValueOrDefault, _clock, _log);

    [Fact]
    public async Task ThePlatformComesBeforeTheEnvironmentAndTheEnvironmentBeforeTheDefault()
    {
        var settings = Settings();
        Assert.Equal((12000, SettingOrigin.Default), (settings.Int("brapi.dailyBudget"), settings.Find("brapi.dailyBudget").Origin));
        _env["BRAPI_DAILY_BUDGET"] = "9000";
        settings = Settings();
        Assert.Equal((9000, SettingOrigin.Env), (settings.Int("brapi.dailyBudget"), settings.Find("brapi.dailyBudget").Origin));
        // The reads above already started a renewal. It ends before the platform changes.
        await settings.RefreshAsync(default);
        _store.Set("brapi.dailyBudget", 8000m);
        _clock.Now += TimeSpan.FromMinutes(1);
        await settings.RefreshAsync(default);
        Assert.Equal((8000, SettingOrigin.Platform), (settings.Int("brapi.dailyBudget"), settings.Find("brapi.dailyBudget").Origin));
        Assert.Equal(TimeSpan.FromSeconds(300), settings.Seconds("market.quote.openSeconds"));
    }

    [Fact]
    public async Task ThePhotoIsReadAgainAfterSixtySecondsAndNotBefore()
    {
        var settings = Settings();
        await settings.RefreshAsync(default);
        _store.Set("brapi.dailyBudget", 8000m);
        _clock.Now += TimeSpan.FromSeconds(59);
        await settings.RefreshAsync(default);
        Assert.Equal((12000, 1), (settings.Int("brapi.dailyBudget"), _store.Reads));
        _clock.Now += TimeSpan.FromSeconds(1);
        await settings.RefreshAsync(default);
        Assert.Equal((8000, 2), (settings.Int("brapi.dailyBudget"), _store.Reads));
    }

    [Fact]
    public async Task AReadAloneStartsTheRefresh()
    {
        _store.Set("brapi.dailyBudget", 8000m);
        var settings = Settings();
        _ = settings.Int("brapi.dailyBudget");
        for (var i = 0; i < 200 && settings.Int("brapi.dailyBudget") != 8000; i++) await Task.Delay(10);
        Assert.Equal((8000, 1), (settings.Int("brapi.dailyBudget"), _store.Reads));
    }

    [Fact]
    public async Task SimultaneousRequestsShareOneRead()
    {
        _store.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = Settings();
        var waiting = Enumerable.Range(0, 20).Select(_ => settings.RefreshAsync(default)).ToArray();
        _store.Gate.SetResult();
        await Task.WhenAll(waiting);
        Assert.Equal(1, _store.Reads);
    }

    [Fact]
    public async Task AStoreThatDoesNotAnswerHoldsARequestForAMomentOnly()
    {
        _store.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = Settings();
        await settings.RefreshAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(12000, settings.Int("brapi.dailyBudget"));
        _store.Gate.SetResult();
    }

    [Fact]
    public async Task AFailedReadKeepsThePhotoAndWithoutOneTheEnvironmentIsUsed()
    {
        _env["BRAPI_BATCH_SIZE"] = "10";
        _store.Down = true;
        var settings = Settings();
        await settings.RefreshAsync(default);
        Assert.Equal(10, settings.Int("brapi.batchSize"));
        _store.Down = false;
        _store.Set("brapi.batchSize", 5m);
        _clock.Now += TimeSpan.FromMinutes(1);
        await settings.RefreshAsync(default);
        Assert.Equal(5, settings.Int("brapi.batchSize"));
        _store.Down = true;
        _clock.Now += TimeSpan.FromMinutes(1);
        await settings.RefreshAsync(default);
        Assert.Equal((5, 3), (settings.Int("brapi.batchSize"), _store.Reads));
    }

    [Fact]
    public async Task ConfigSourceEnvNeverReadsThePlatform()
    {
        _env["CONFIG_SOURCE"] = "env";
        _store.Set("brapi.dailyBudget", 8000m);
        var settings = Settings();
        await settings.RefreshAsync(default);
        Assert.Equal((12000, 0, SettingsSource.Env), (settings.Int("brapi.dailyBudget"), _store.Reads, settings.Current.Source));
    }

    [Fact]
    public async Task AValueOutsideTheLimitsFallsToTheDefaultAndIsLoggedOnceWithoutTheValue()
    {
        _env["BRAPI_BATCH_SIZE"] = "77";
        _env["GEMINI_PRIMARY_MODEL"] = "private/../name";
        _store.Set("brapi.maxConcurrency", 99m);
        _store.Set("retired.key", "x");
        var settings = Settings();
        for (var i = 0; i < 3; i++)
        {
            await settings.RefreshAsync(default);
            _clock.Now += TimeSpan.FromMinutes(1);
        }
        Assert.Equal(20, settings.Int("brapi.batchSize"));
        Assert.Equal(8, settings.Int("brapi.maxConcurrency"));
        Assert.Equal("gemini-4-hydrogen", settings.Text("ai.primaryModel"));
        Assert.Equal(3, _log.Said.Count);
        Assert.DoesNotContain(_log.Said, l => l.Contains("77") || l.Contains("private"));
    }

    [Fact]
    public void TheEnvironmentIsReadAsTheCodeOfTodayReadsIt()
    {
        foreach (var name in new[] { "BRAPI_DAILY_BUDGET", "BRAPI_QUOTE_DAILY_BUDGET", "BRAPI_RECONCILE_BUDGET", "BRAPI_MONTHLY_QUOTA" }) _env[name] = "12.000";
        _env["BRAPI_BATCH_SIZE"] = "";
        _env["CNT_DISABLE_RISK"] = "1";
        _env["CNT_DISABLE_FIRE"] = "true";
        _env["Market:BdiEnabled"] = "True";
        _env["DISABLED_MARKET_ADAPTERS"] = " Rates, unknown,treasury,Investidor10";
        _env["Portfolio:Maintenance"] = "purge";
        var settings = Settings();
        // A ceiling that cannot be read is the one of the free plan, never the contracted one.
        Assert.Equal((30, 5, 10), (settings.Int("brapi.dailyBudget"), settings.Int("brapi.quoteDailyBudget"), settings.Int("brapi.reconcileBudget")));
        Assert.Equal(500_000, settings.Int("brapi.monthlyQuota"));
        Assert.Equal((20, SettingOrigin.Default), (settings.Int("brapi.batchSize"), settings.Find("brapi.batchSize").Origin));
        Assert.False(settings.Bool("flags.riskEnabled"));
        Assert.True(settings.Bool("flags.fireEnabled"));
        Assert.True(settings.Bool("flags.bdiEnabled"));
        Assert.Equal(["rates", "treasury", "investidor10"], settings.List("market.disabledAdapters"));
        // That variable chooses what the clean-up job does. It is not a switch.
        Assert.False(settings.Bool("flags.maintenance"));
    }

    [Theory]
    [InlineData("platform")]
    [InlineData("env")]
    public async Task ASourceThatNoLongerExistsIsToldAndDoesNotTurnTheOthersOn(string origin)
    {
        if (origin == "env") _env["DISABLED_MARKET_ADAPTERS"] = "investidor10, retired,";
        else _store.Set("market.disabledAdapters", new object[] { "investidor10", "retired" });
        var settings = Settings();
        for (var i = 0; i < 3; i++)
        {
            await settings.RefreshAsync(default);
            _clock.Now += TimeSpan.FromMinutes(1);
        }
        Assert.Equal(["investidor10"], settings.List("market.disabledAdapters"));
        // Once, with where it is and what is accepted, and never with what was written.
        var said = Assert.Single(_log.Said);
        Assert.Contains($"market.disabledAdapters ({origin})", said);
        Assert.Contains("fundamentus, investidor10", said);
        Assert.DoesNotContain("retired", said);
    }

    [Fact]
    public void AKeyOutsideTheCatalogOrOfAnotherTypeIsAMistakeOfTheCode()
    {
        var settings = Settings();
        Assert.Throws<ArgumentException>(() => settings.Int("other"));
        Assert.Throws<ArgumentException>(() => settings.Int("flags.aiEnabled"));
    }
}
