using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Infrastructure;
using CompreiNoTopo.Tests.Settings;
using Google.Cloud.Firestore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace CompreiNoTopo.Tests.Insights;

/// The acceptance of the first wave of jornada-de-ia, through the routes. Synthetic tickers and numbers only.
public sealed class InsightRoutesTests
{
    private const string Ai = "/api/v1/ai", A = "user@test.com", B = "admin@test.com";

    private sealed class Model : IInvestorAnalysis
    {
        public int Calls;
        public int? Fails;
        public object GetStatus() => new { configured = true };
        public Task<object> AnalyzeAssetAsync(AnalyzeAssetRequest body, CancellationToken ct) => Answer();
        public Task<object> GenerateMarketBriefingAsync(MarketBriefingRequest body, CancellationToken ct) => Answer();
        public Task<object> AnalyzeImportAsync(AnalyzeImportRequest body, CancellationToken ct) => Answer();
        private Task<object> Answer()
        {
            Calls++;
            return Fails is { } status ? throw new AnalysisUnavailableException(status, "provider") : Task.FromResult<object>(new { ok = true });
        }
    }

    internal sealed class Logs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];
        public ILogger CreateLogger(string name) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) =>
            Lines.Enqueue(format(state, error) + error);
        public void Dispose() { }
    }

    private sealed class App : IDisposable
    {
        private readonly WebApplicationFactory<Program> _root = new();
        private readonly WebApplicationFactory<Program> _host;
        private readonly MemorySettingsStore _settings = new();
        public Model Model { get; } = new();
        public Logs Logs { get; } = new();
        public IInsightStore Store { get; }

        public App(FirestoreDbFactory? real = null, params (string Key, object Value)[] settings)
        {
            foreach (var (key, value) in settings) _settings.Set(key, value);
            Store = real is null ? new MemoryInsights() : new FirestoreInsightStore(real);
            _host = _root.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
                builder.UseSetting("Security:AllowedEmails", $"{A},{B}");
                builder.ConfigureLogging(l => l.AddProvider(Logs));
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IAccountStatus, ActiveAccount>();
                    services.AddSingleton<ISettingsStore>(_settings);
                    services.AddSingleton<IInvestorAnalysis>(Model);
                    services.AddSingleton(Store);
                    services.AddSingleton<IAiBudget>(sp =>
                    {
                        var view = sp.GetRequiredService<ISettings>();
                        return real is null ? new MemoryBudget(() => view.Int("ai.dailyPerOwner"), () => view.Int("ai.dailyTotal"))
                            : new FirestoreAiBudget(real, view, TimeProvider.System);
                    });
                });
            });
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> Ask(string? who, HttpMethod method, string path, object? body = null)
        {
            using var client = _host.CreateClient();
            if (who is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(who, false));
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await client.SendAsync(request);
            if (who is not null && response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
        }

        public Task<(HttpStatusCode Status, JsonElement Body)> Get(string who, string path) => Ask(who, HttpMethod.Get, Ai + path);
        public Task<(HttpStatusCode Status, JsonElement Body)> Put(string who, string path, object body) => Ask(who, HttpMethod.Put, Ai + path, body);

        public async Task<string[]> Seen(string who) =>
            [.. (await Get(who, "/findings/seen")).Body.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!)];

        public void Dispose()
        {
            _host.Dispose();
            _root.Dispose();
        }
    }

    private static string? Reason((HttpStatusCode, JsonElement Body) answer) => answer.Body.GetProperty("reason").GetString();

    private static WeeklyLetter Letter(int week) => new($"2027-S{week:D2}", "Abertura", [new("asset_weight:ABCD3:2027T1", "Texto")], "Fecho",
        ["asset_weight:ABCD3:2027T1"], "gemini-test", false, new(2027, 1, 4, 12, 0, 0, TimeSpan.Zero));

    private static async Task Acceptance(App app)
    {
        // Letters: empty, then the newest first, each account with its own.
        Assert.Equal(0, (await app.Get(A, "/letters")).Body.GetProperty("letters").GetArrayLength());
        foreach (var week in new[] { 2, 1, 3 }) await app.Store.AddLetterAsync(A, Letter(week), default);
        var letters = (await app.Get(A, "/letters?limit=2")).Body.GetProperty("letters");
        Assert.Equal(["2027-S03", "2027-S02"], letters.EnumerateArray().Select(l => l.GetProperty("week").GetString()));
        Assert.Equal("asset_weight:ABCD3:2027T1", letters[0].GetProperty("items")[0].GetProperty("findingId").GetString());
        Assert.Equal(0, (await app.Get(B, "/letters")).Body.GetProperty("letters").GetArrayLength());
        foreach (var limit in new[] { 0, 27 })
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_limit"), ((await app.Get(A, "/letters?limit=" + limit)).Status, Reason(await app.Get(A, "/letters?limit=" + limit))));

        // A thesis is created without a base, and edited only with the version in force.
        const string first = "Fica pela margem. ", thesis = "/theses/ABCD3";
        var created = await app.Put(A, "/theses/abcd3.SA", new { text = first });
        Assert.Equal(HttpStatusCode.OK, created.Status);
        Assert.Equal(("ABCD3", first, 1), (created.Body.GetProperty("ticker").GetString(), created.Body.GetProperty("text").GetString(), created.Body.GetProperty("version").GetInt32()));
        foreach (var edit in new object[] { new { text = "Outra" }, new { text = "Outra", baseVersion = 2 }, new { text = first } })
        {
            var refused = await app.Put(A, thesis, edit);
            Assert.Equal((HttpStatusCode.Conflict, "stale_version"), (refused.Status, Reason(refused)));
        }
        // Nothing to base it on.
        Assert.Equal(HttpStatusCode.Conflict, (await app.Put(A, "/theses/WXYZ4", new { text = "Outra", baseVersion = 1 })).Status);

        var verdict = new ThesisVerdict("standing", "Margem estável.", "2026-09-30", new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), "gemini-test");
        Assert.Null(await app.Store.SaveVerdictAsync(A, "ABCD3", 2, verdict, default));
        Assert.NotNull(await app.Store.SaveVerdictAsync(A, "ABCD3", 1, verdict, default));
        // The same text is not a change, so the verdict stays.
        var same = await app.Put(A, thesis, new { text = first, baseVersion = 1 });
        Assert.Equal((1, "standing"), (same.Body.GetProperty("version").GetInt32(), same.Body.GetProperty("verdict").GetString()));
        Assert.Equal(2, (await app.Put(A, thesis, new { text = "Outra", baseVersion = 1 })).Body.GetProperty("version").GetInt32());
        var stored = Assert.Single((await app.Get(A, "/theses")).Body.GetProperty("theses").EnumerateArray());
        Assert.Equal("Outra", stored.GetProperty("text").GetString());
        foreach (var field in new[] { "verdict", "reason", "reference", "checkedAt", "model" })
            Assert.Equal(JsonValueKind.Null, stored.GetProperty(field).ValueKind);

        // Another account has its own of the same ticker, and deletes only its own.
        Assert.Equal(0, (await app.Get(B, "/theses")).Body.GetProperty("theses").GetArrayLength());
        Assert.Equal(1, (await app.Put(B, thesis, new { text = "De outra conta" })).Body.GetProperty("version").GetInt32());
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.NoContent, (await app.Ask(B, HttpMethod.Delete, Ai + thesis)).Status);
        Assert.Equal(0, (await app.Get(B, "/theses")).Body.GetProperty("theses").GetArrayLength());
        Assert.Equal(1, (await app.Get(A, "/theses")).Body.GetProperty("theses").GetArrayLength());

        // Two devices at the same time, and an unknown kind among the valid ones.
        string Id(int i, string kind = "asset_weight") => $"{kind}:SYN{i}:2027T1";
        await Task.WhenAll(app.Put(A, "/findings/seen", new { ids = new[] { Id(1), Id(2), Id(3), Id(4, "unknown") } }),
            app.Put(A, "/findings/seen", new { ids = new[] { Id(5), "class_drift:Ações BR:2027T1" } }));
        Assert.Equal(new[] { Id(1), Id(2), Id(3), Id(5), "class_drift:Ações BR:2027T1" }.Order(), (await app.Seen(A)).Order());
        Assert.Empty(await app.Seen(B));
        var before = await app.Seen(A);
        foreach (var body in new object[] { new { }, new { ids = new string?[] { null, "", "asset_weight", "asset_weight::2027T1", "asset_weight:A:B:C",
            "asset_weight:A\n:2027T1", "asset_weight:" + new string('A', 70) + ":2027T1" } } })
            Assert.Equal(before, (await app.Put(A, "/findings/seen", body)).Body.GetProperty("ids").EnumerateArray().Select(i => i.GetString()));
        Assert.Equal(before, await app.Seen(A));
        // Fifty at a time and two hundred in all. The oldest go.
        for (var part = 0; part < 4; part++)
            await app.Put(A, "/findings/seen", new { ids = Enumerable.Range(100 + part * 50, 51).Select(i => Id(i)) });
        var full = await app.Seen(A);
        Assert.Equal((200, false, true, false), (full.Length, full.Contains(Id(1)), full.Contains(Id(100)), full.Contains(Id(300))));
        await app.Put(A, "/findings/seen", new { ids = Enumerable.Range(400, 10).Select(i => Id(i)) });
        full = await app.Seen(A);
        Assert.Equal((200, true, Id(400)), (full.Length, full.Contains(Id(299)), full[0]));
        Assert.Equal(0, app.Model.Calls);
        Assert.Equal(0, (await app.Get(A, "/budget")).Body.GetProperty("used").GetInt32());
    }

    private static async Task Limits(App app)
    {
        static object Brief() => new { };
        Task<(HttpStatusCode Status, JsonElement Body)> Call(string who, string route = Ai + "/market-briefing") => app.Ask(who, HttpMethod.Post, route, Brief());
        var budget = (await app.Get(A, "/budget")).Body;
        Assert.Equal(["day", "limit", "remaining", "totalExhausted", "used"], budget.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal((0, 2, 2), (budget.GetProperty("used").GetInt32(), budget.GetProperty("limit").GetInt32(), budget.GetProperty("remaining").GetInt32()));
        // A call that the provider fails counts, and its refusal by pace has no reason.
        app.Model.Fails = 429;
        var pace = await Call(A, "/api/ai/analyze-import");
        Assert.Equal((HttpStatusCode.TooManyRequests, false), (pace.Status, pace.Body.TryGetProperty("reason", out _)));
        app.Model.Fails = null;
        Assert.Equal(HttpStatusCode.OK, (await Call(A)).Status);
        foreach (var route in new[] { "/api/v1/ai/", "/api/ai/" }.SelectMany(p => new[] { "analyze-asset", "market-briefing", "analyze-import" }.Select(r => p + r)))
        {
            var refused = await Call(A, route);
            Assert.Equal((HttpStatusCode.TooManyRequests, "daily_limit", "owner"), (refused.Status, Reason(refused), refused.Body.GetProperty("scope").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(refused.Body.GetProperty("error").GetString()));
        }
        Assert.Equal(2, app.Model.Calls);
        budget = (await app.Get(A, "/budget")).Body;
        Assert.Equal((2, 0, false), (budget.GetProperty("used").GetInt32(), budget.GetProperty("remaining").GetInt32(), budget.GetProperty("totalExhausted").GetBoolean()));
        // Another account goes on.
        Assert.Equal(0, (await app.Get(B, "/budget")).Body.GetProperty("used").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Call(B)).Status);
        var line = app.Logs.Lines.First(l => l.Contains("limit:owner"));
        Assert.Contains("/ai/", line);
        Assert.DoesNotContain(app.Logs.Lines, l => l.Contains("limit:") && l.Contains(A));
    }

    [Fact]
    public async Task TheRoutesKeepWhatEachAccountWrote()
    {
        using var app = new App(null, ("limits.rate.aiPerMinute", 120m));
        await Acceptance(app);
    }

    [Fact]
    public async Task TheLimitOfTheDayIsOfEachAccountAndHasItsReason()
    {
        using var app = new App(null, ("ai.dailyPerOwner", 2m));
        await Limits(app);
    }

    [Fact]
    public async Task TheLimitOfThePlatformIsForEverybody()
    {
        using var app = new App(null, ("ai.dailyTotal", 10m));
        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.OK, (await app.Ask(A, HttpMethod.Post, Ai + "/market-briefing", new { })).Status);
        var refused = await app.Ask(B, HttpMethod.Post, Ai + "/market-briefing", new { });
        Assert.Equal((HttpStatusCode.TooManyRequests, "daily_limit", "total"), (refused.Status, Reason(refused), refused.Body.GetProperty("scope").GetString()));
        Assert.True((await app.Get(B, "/budget")).Body.GetProperty("totalExhausted").GetBoolean());
        Assert.Equal(10, app.Model.Calls);
    }

    [Fact]
    public async Task TheRefusalByPaceHasNoReasonOfTheDay()
    {
        using var app = new App(null, ("limits.rate.aiPerMinute", 1m));
        // The photo of the settings comes with the first request.
        await app.Ask(A, HttpMethod.Get, Ai + "/status");
        Assert.Equal(HttpStatusCode.OK, (await app.Ask(A, HttpMethod.Post, Ai + "/market-briefing", new { })).Status);
        var refused = await app.Ask(A, HttpMethod.Post, Ai + "/market-briefing", new { });
        Assert.Equal((HttpStatusCode.TooManyRequests, JsonValueKind.Undefined), (refused.Status, refused.Body.ValueKind));
    }

    [Fact]
    public async Task WithTheAiOffEveryRouteAnswersAndTheLimitIsNotSpent()
    {
        using var app = new App(null, ("flags.aiEnabled", false));
        Assert.Equal(HttpStatusCode.OK, (await app.Put(A, "/theses/ABCD3", new { text = "Texto" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await app.Put(A, "/findings/seen", new { ids = new[] { "top_three:carteira:2027T1" } })).Status);
        foreach (var path in new[] { "/budget", "/letters", "/theses", "/findings/seen" }) Assert.Equal(HttpStatusCode.OK, (await app.Get(A, path)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await app.Ask(A, HttpMethod.Delete, Ai + "/theses/ABCD3")).Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Ask(A, HttpMethod.Post, Ai + "/market-briefing", new { })).Status);
        Assert.Equal(0, (await app.Get(A, "/budget")).Body.GetProperty("used").GetInt32());
        Assert.Equal(0, app.Model.Calls);
    }

    [Fact]
    public async Task AThesisOutOfTheRuleIsRefusedWithItsReason()
    {
        using var app = new App(null, ("limits.rate.aiPerMinute", 120m));
        foreach (var text in new[] { null, "", "   ", new string('a', 241), "duas\nlinhas" })
        {
            var refused = await app.Put(A, "/theses/ABCD3", new { text });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "invalid_text"), (refused.Status, Reason(refused)));
        }
        foreach (var ticker in new[] { "AB..CD", "A%20B", "__X__", "-", new string('A', 17) })
        {
            var refused = await app.Put(A, "/theses/" + ticker, new { text = "Texto" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "invalid_ticker"), (refused.Status, Reason(refused)));
            Assert.Equal(HttpStatusCode.NoContent, (await app.Ask(A, HttpMethod.Delete, Ai + "/theses/" + ticker)).Status);
        }
        Assert.Equal(HttpStatusCode.OK, (await app.Put(A, "/theses/SYN0", new { text = new string('a', 240) })).Status);
        for (var i = 1; i < 60; i++) await app.Store.SaveThesisAsync(A, $"SYN{i}", "Texto", null, DateTimeOffset.UtcNow, default);
        var many = await app.Put(A, "/theses/SYN60", new { text = "Texto" });
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "too_many"), (many.Status, Reason(many)));
        // One of the sixty can still be edited, and another account is not held.
        Assert.Equal(HttpStatusCode.OK, (await app.Put(A, "/theses/SYN1", new { text = "Outro", baseVersion = 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await app.Put(B, "/theses/SYN60", new { text = "Texto" })).Status);
    }

    [Theory]
    [InlineData("GET", "/budget")]
    [InlineData("GET", "/letters")]
    [InlineData("GET", "/theses")]
    [InlineData("PUT", "/theses/ABCD3")]
    [InlineData("DELETE", "/theses/ABCD3")]
    [InlineData("GET", "/findings/seen")]
    [InlineData("PUT", "/findings/seen")]
    public async Task EveryRouteAsksForATokenAndHasNoAlias(string method, string path)
    {
        using var app = new App();
        object? body = method == "PUT" ? new { text = "Texto", ids = Array.Empty<string>() } : null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Ask(null, new(method), Ai + path, body)).Status);
        Assert.NotEqual(HttpStatusCode.Unauthorized, (await app.Ask(A, new(method), Ai + path, body)).Status);
        // The matrix is compared with the routes that exist in AccessTests.
        var route = path.Replace("ABCD3", "{ticker}", StringComparison.Ordinal);
        Assert.Contains($"{method} {Ai}{route}", CompreiNoTopo.Api.Security.AccessMatrix.Routes.Keys);
        Assert.DoesNotContain($"{method} /api/ai{route}", CompreiNoTopo.Api.Security.AccessMatrix.Routes.Keys);
    }

    internal static FirestoreDb Emulator()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        return new FirestoreDbBuilder
        {
            ProjectId = "demo-insights-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealStoreHasTheSameAcceptance()
    {
        using var app = new App(new(Emulator()), ("limits.rate.aiPerMinute", 120m));
        await Acceptance(app);
        using var limited = new App(new(Emulator()), ("ai.dailyPerOwner", 2m));
        await Limits(limited);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealCountIsOfTheDayOfUtcAndIsCut()
    {
        var db = Emulator();
        var factory = new FirestoreDbFactory(db);
        var clock = new ManualClock { Now = new(2027, 1, 1, 23, 59, 0, TimeSpan.Zero) };
        var settings = new MemorySettingsStore();
        settings.Set("ai.dailyPerOwner", 3m);
        settings.Set("ai.dailyTotal", 10m);
        var view = new CompreiNoTopo.Infrastructure.Settings.PlatformSettings(settings, _ => null, clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CompreiNoTopo.Infrastructure.Settings.PlatformSettings>.Instance);
        await view.ReadAsync(default);
        var budget = new FirestoreAiBudget(factory, view, clock);
        var days = db.Collection("users").Document("owner").Collection("aiDays");
        // The 34 days before today stay, and the older ones go.
        for (var i = 30; i <= 40; i++)
        {
            var day = clock.Now.AddDays(-i).ToString("yyyy-MM-dd");
            await days.Document(day).SetAsync(new { day, calls = 1 });
        }

        // At the same time, no more than the limit gets through.
        var taken = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            try { await budget.TakeAsync("owner", default); return "ok"; }
            catch (DailyLimitException e) { return e.Scope; }
            catch (FirestoreUnavailableException) { return "busy"; }
        }));
        Assert.True(taken.Count(t => t == "ok") <= 3);
        while ((await budget.ReadAsync("owner", default)).Remaining > 0) await budget.TakeAsync("owner", default);
        Assert.Equal("owner", (await Assert.ThrowsAsync<DailyLimitException>(() => budget.TakeAsync("owner", default))).Scope);
        Assert.Equal(new("2027-01-01", 3, 3, 0, false), await budget.ReadAsync("owner", default));
        Assert.Equal(["2026-11-28", "2026-11-29", "2026-11-30", "2026-12-01", "2026-12-02", "2027-01-01"], (await days.GetSnapshotAsync()).Documents.Select(d => d.Id).Order());
        var stored = (await days.Document("2027-01-01").GetSnapshotAsync()).ToDictionary();
        Assert.Equal(["calls", "day"], stored.Keys.Order());

        // The total is what the record of use counted, with the repeated ones.
        var usage = new FirestoreAiUsage(factory, clock);
        await usage.RecordAsync([new("market-briefing", "m1", 6, 0, 0, null, null), new("letters", "m2", 3, 0, 0, null, null)], default);
        await budget.TakeAsync("other", default);
        await usage.RecordAsync([new("letters", "m1", 1, 0, 0, null, null)], default);
        Assert.Equal("total", (await Assert.ThrowsAsync<DailyLimitException>(() => budget.TakeAsync("other", default))).Scope);
        Assert.Equal(new("2027-01-01", 1, 3, 2, true), await budget.ReadAsync("other", default));

        // Another day begins at midnight of UTC for both.
        clock.Now = clock.Now.AddMinutes(2);
        await budget.TakeAsync("owner", default);
        Assert.Equal(new("2027-01-02", 1, 3, 2, false), await budget.ReadAsync("owner", default));
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealStoreKeepsOneLetterAWeekOneAnswerAQuestionAndOneNoteATicker()
    {
        var db = Emulator();
        var factory = new FirestoreDbFactory(db);
        var store = new FirestoreInsightStore(factory);
        // Two requests at the same time leave one letter, and both answer with it.
        var pair = await Task.WhenAll(new[] { "a", "b" }.Select(o => store.AddLetterAsync(A, Letter(1) with { Opening = o }, default)));
        Assert.Equal(pair[0].Opening, pair[1].Opening);
        Assert.Equal(pair[0].Opening, (await store.ReadLetterAsync(A, "2027-S01", default))!.Opening);
        for (var week = 2; week <= 28; week++) await store.AddLetterAsync(A, Letter(week), default);
        var letters = await store.ReadLettersAsync(A, 100, default);
        Assert.Equal((26, "2027-S28", "2027-S03"), (letters.Count, letters[0].Week, letters[^1].Week));
        Assert.Equivalent(Letter(28), letters[0]);
        Assert.Null(await store.ReadLetterAsync(B, "2027-S28", default));
        var fields = (await db.Document($"users/{A}/letters/2027-S28").GetSnapshotAsync()).ToDictionary().Keys.Order();
        Assert.Equal(["closing", "findingIds", "generatedAt", "items", "model", "opening", "usedFallback", "week"], fields);

        var answer = new StoredAnswer("goal_gap", "3", "Texto", "gemini-test", Letter(1).GeneratedAt);
        await store.SaveAnswerAsync(A, answer, default);
        await store.SaveAnswerAsync(A, answer with { Revision = "4" }, default);
        Assert.Equal(answer with { Revision = "4" }, await store.ReadAnswerAsync(A, "goal_gap", default));
        Assert.Null(await store.ReadAnswerAsync(B, "goal_gap", default));

        // The sixtieth is the last one, also when many come at the same time.
        for (var i = 0; i < 59; i++) await store.SaveThesisAsync(A, $"SYN{i}", "Texto", null, DateTimeOffset.UtcNow, default);
        Assert.Equal(ThesisOutcome.Saved, (await store.SaveThesisAsync(A, "SYN59", "Texto", null, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(ThesisOutcome.TooMany, (await store.SaveThesisAsync(A, "SYN60", "Texto", null, DateTimeOffset.UtcNow, default)).Outcome);
        Assert.Equal(60, (await store.ReadThesesAsync(A, default)).Count);

        var notes = new FirestoreSharedNotes(factory);
        var note = new EarningsNote("ABCD3", "2026-09-30", "Título", ["a", "b", "c"], "Atenção", "gemini-test", Letter(1).GeneratedAt);
        Assert.Null(await notes.ReadAsync("ABCD3", default));
        await notes.SaveAsync(note, default);
        await notes.SaveAsync(note with { EndDate = "2026-06-30" }, default);
        Assert.Equivalent(note, await notes.ReadAsync("ABCD3", default));
        await notes.SaveAsync(note with { EndDate = "2026-12-31" }, default);
        Assert.Equal("2026-12-31", (await notes.ReadAsync("ABCD3", default))!.EndDate);
    }
}
