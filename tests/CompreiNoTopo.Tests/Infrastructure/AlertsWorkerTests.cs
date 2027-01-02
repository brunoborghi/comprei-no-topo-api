using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Jobs;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Tests.Analytics;
using CompreiNoTopo.Tests.Application;
using Google.Api.Gax.Grpc;
using Google.Cloud.Firestore;
using Google.Cloud.Firestore.V1;
using Grpc.Core;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

// The whole evaluation against the emulator. Everything here is synthetic.
[Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
public sealed class AlertsWorkerTests
{
    private const string Emulator = "127.0.0.1:18631";
    // 14:50 of a Tuesday in Brasília.
    private static readonly DateTimeOffset Trading = new(2027, 1, 5, 17, 50, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Evening = new(2027, 1, 5, 23, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Armed = new(2027, 1, 4, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Trading;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Quotes(Clock clock) : OfflineQuoteProvider
    {
        public readonly List<string[]> Asked = [];
        public readonly Dictionary<string, (double Price, double? Change, bool Operational)> Prices = [];
        public Func<Task>? Meanwhile;
        public override async Task<Dictionary<string, LiveQuoteEntry>> GetQuotesAsync(string[] tickers, CancellationToken ct)
        {
            Asked.Add(tickers);
            if (Meanwhile != null) await Meanwhile();
            return tickers.Where(Prices.ContainsKey).ToDictionary(t => t, t => new LiveQuoteEntry(t, Prices[t].Price, Prices[t].Change, "BRL", "brapi", clock.Now.ToString("O"))
            {
                Clock = new("brapi", clock.Now.AddMinutes(-15).ToString("O"), "America/Sao_Paulo", "REGULAR", clock.Now.ToString("O"), 38, Prices[t].Operational)
            });
        }
    }

    private sealed class Market(Clock clock) : ITradingCalendar, IMarketSessions, IConsolidatedMarketReader, IListedFundKindReader
    {
        public bool Holiday;
        public double? Book;
        public Task<TradingSessions> ReadAsync(DateOnly around, CancellationToken ct) => Task.FromResult(new TradingSessions(
            new Dictionary<int, IReadOnlyDictionary<DateOnly, TimeOnly?>> { [around.Year] = Holiday ? new Dictionary<DateOnly, TimeOnly?> { [around] = null } : new() }));
        // As the first question of a process that has not read the calendar yet.
        public MarketSessionsView Read() => new(new(clock.Now.Hour is >= 13 and < 21, null), new(true, null), new(true, null), new(true, null));
        public Task<ConsolidatedMarket?> ReadAsync(string ticker, string? category, CancellationToken ct) => Task.FromResult(Book is null ? null :
            new ConsolidatedMarket("FIIs", clock.Now, new(null, null, null, null, null, null, null, null, Vpa: Book), null, null, null, "single", [], [], []));
        public Task<string?> ReadKindAsync(string ticker, CancellationToken ct) => Task.FromResult<string?>(ticker == "TEST11" ? "fii" : "stock");
    }

    private sealed class Push : IPushSender
    {
        public readonly List<(PushMessage Message, string[] Tokens)> Sent = [];
        public HashSet<string> Gone = [];
        public bool Down, Broken;
        public Task<PushResult> SendAsync(PushMessage message, IReadOnlyList<string> tokens, CancellationToken ct)
        {
            if (Broken) throw new HttpRequestException("synthetic");
            Sent.Add((message, [.. tokens]));
            return Task.FromResult(Down ? new PushResult(0, []) : new PushResult(tokens.Count(t => !Gone.Contains(t)), [.. tokens.Where(Gone.Contains)]));
        }
    }

    private sealed class Scene
    {
        public readonly FirestoreDb Db;
        public readonly Clock Clock = new();
        public readonly Quotes Quotes;
        public readonly Market Market;
        public readonly Push Push = new();
        public readonly FirestoreSharedMarketRepository Shared;
        public IProductEvents? Measured;
        private readonly string _role;

        public Scene(string role = "worker")
        {
            Assert.Equal(Emulator, Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
            Db = new FirestoreDbBuilder
            {
                ProjectId = "demo-alerts-" + Guid.NewGuid().ToString("N")[..8],
                EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
            }.Build();
            (_role, Quotes, Market, Shared) = (role, new(Clock), new(Clock), new(new FirestoreDbFactory(Db)));
        }

        /// The counts alone. What was considered and the reason have their own test.
        public async Task<AlertsEvaluation> Run() => await Whole() with { Considered = null, Reason = null };

        public async Task<AlertsEvaluation> Whole()
        {
            var reading = await Evaluate(new NamedAlertStore(Db), NullLogger<AlertsWorker>.Instance);
            Assert.Null(reading.Reason);
            return reading.Value!;
        }

        public async Task<SourceReading<AlertsEvaluation>> Evaluate(NamedAlertStore store, ILogger<AlertsWorker> logger, NamedAlertStore? street = null)
        {
            // Another instance each time: nothing depends on what a process remembers.
            using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 512 });
            await Db.Document("jobControl/schedule").SetAsync(new { source = "worker", generation = 1 });
            var jobs = new JobReservations(new FirestoreDbFactory(Db), new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:Role"] = _role }).Build());
            return await new AlertsWorker(store, jobs, Quotes, Market, Market, Shared, Market, Market, Push,
                new NamedStreetModeReader(street ?? store, cache, NullLogger<NamedStreetModeReader>.Instance), cache, Clock, logger, Measured).EvaluateAsync(default);
        }

        public Task<AlertsEvaluation> Next()
        {
            Clock.Now = Clock.Now.AddMinutes(5);
            return Run();
        }

        public async Task<DocumentReference> Alert(string id, string rule, double target, string ticker = "TEST3", string owner = "A", DateTimeOffset? armed = null,
            string? ownerField = null, bool active = true)
        {
            var at = (armed ?? Armed).UtcDateTime;
            var alert = Db.Document($"users/{owner}/priceAlerts/{id}");
            await alert.SetAsync(new { ownerId = ownerField ?? owner, ticker, ruleType = rule, targetValue = target, note = "", active, createdAt = at, updatedAt = at });
            return alert;
        }

        public Task Device(string id, string platform = "web", string owner = "A") => Db.Document($"users/{owner}/devices/{id}")
            .SetAsync(new { ownerId = owner, token = "token-" + id, platform, updatedAt = Armed.UtcDateTime });

        public Task Street(bool enabled, string owner = "A") => Db.Document($"users/{owner}/safety/street")
            .SetAsync(new { ownerId = owner, enabled, salt = new string('0', 32), updatedAt = Armed.UtcDateTime });

        public async Task<IReadOnlyList<DocumentSnapshot>> Notices(string owner = "A") => (await Db.Collection($"users/{owner}/notices").GetSnapshotAsync()).Documents;

        public Task Events(params ServerCorporateEvent[] events) => Shared.SaveCachedCorporateEventsAsync(events[0].Ticker, events, default);
    }

    /// The database of the app when it refuses the query of the group. The emulator never does.
    private sealed class Refusing(string message) : FirestoreClient
    {
        public override RunQueryStream RunQuery(RunQueryRequest request, CallSettings? settings = null) =>
            throw new RpcException(new Status(StatusCode.FailedPrecondition, message));
    }

    private sealed class Logs : ILogger<AlertsWorker>
    {
        public readonly List<(LogLevel Level, string Text)> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) => Lines.Add((level, format(state, error)));
    }

    private static ServerCorporateEvent Income(string id, string day, double amount, DateOnly? announced, string kind = "jcp", string? pay = "2027-03-20", string ticker = "TEST3") =>
        new(id, ticker, kind, day, pay, amount, null, null, null, "BRL", "b3", "JCP", Announcement: announced);

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task ARefusedQueryFailsTheRunAndTheWholeMessageIsLogged()
    {
        const string message = "The query requires an index. You can create it here: https://console.firebase.google.com/project/demo/firestore/indexes?create=abc";
        var scene = new Scene();
        var logs = new Logs();

        var refused = await Assert.ThrowsAsync<RpcException>(() =>
            scene.Evaluate(new NamedAlertStore(FirestoreDb.Create("demo-refused", new Refusing(message))), logs));

        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        var (level, text) = Assert.Single(logs.Lines);
        Assert.Equal(LogLevel.Error, level);
        Assert.Contains("FailedPrecondition", text);
        Assert.Contains(message, text);
        Assert.Empty(scene.Quotes.Asked);
        Assert.Empty(scene.Push.Sent);
    }

    [IntegrationTheory("FIRESTORE_EMULATOR_HOST", Emulator)]
    [InlineData("2027-01-05T17:50:00Z", "", 0, 0, "no_active_alerts")]
    [InlineData("2027-01-05T17:50:00Z", "above_price", 1, 1, null)]
    [InlineData("2027-01-05T23:30:00Z", "above_price", 1, 0, "market_closed")]
    [InlineData("2027-01-01T17:50:00Z", "above_price", 1, 0, "no_session")]
    [InlineData("2027-01-02T17:50:00Z", "above_price", 1, 0, "no_session")]
    [InlineData("2027-01-05T17:50:00Z", "income", 1, 0, "incomes_after_close")]
    [InlineData("2027-01-01T17:50:00Z", "income", 1, 1, null)]
    public async Task ARunWithNothingToEvaluateSaysWhyAndItsReceiptExpires(string now, string rule, int considered, int evaluated, string? reason)
    {
        var scene = new Scene();
        scene.Clock.Now = DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture);
        scene.Market.Holiday = now.StartsWith("2027-01-01", StringComparison.Ordinal);
        if (rule != "") await scene.Alert("one", rule == "income" ? AlertRules.Income : rule, 40, armed: scene.Clock.Now.AddDays(-1));
        var logs = new Logs();
        var result = (await scene.Evaluate(new NamedAlertStore(scene.Db), logs)).Value!;
        Assert.Equal((considered, evaluated, reason), (result.Considered, result.Evaluated, result.Reason));
        var (_, text) = Assert.Single(logs.Lines);
        Assert.Contains($"Considerados {considered}, avaliados {evaluated}", text);
        Assert.EndsWith("motivo " + (reason ?? "-"), text);
        Assert.DoesNotContain("TEST3", text);

        // The same window again gives the same answer, and the receipt leaves after a week.
        Assert.Equal(result, await scene.Whole());
        var run = Assert.Single((await scene.Db.Collection("jobRuns").GetSnapshotAsync()).Documents);
        Assert.InRange(run.GetValue<DateTimeOffset>("expiresAt"), DateTimeOffset.UtcNow.AddDays(6.9), DateTimeOffset.UtcNow.AddDays(7.1));
    }

    /// The version of the other jobs is asked for again at any time, so their receipts stay.
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task OnlyAReceiptWithATermExpires()
    {
        var scene = new Scene();
        var jobs = new JobReservations(new FirestoreDbFactory(scene.Db), new ConfigurationBuilder().Build());
        await jobs.RunAsync("other", "1", TimeSpan.FromSeconds(30), (_, _) => Task.FromResult(1), _ => true, default);
        Assert.False(Assert.Single((await scene.Db.Collection("jobRuns").GetSnapshotAsync()).Documents).ContainsField("expiresAt"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task ACrossedPriceFiresOnceAndTheAlertRests()
    {
        var scene = new Scene();
        var alert = await scene.Alert("one", "above_price", 40);
        await scene.Alert("far", "above_price", 50);
        await scene.Alert("rested", "above_price", 1, active: false);
        await scene.Device("browser");
        await scene.Device("phone", "android");
        await scene.Device("tablet", "ios");
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);

        Assert.Equal(new AlertsEvaluation(2, 1, 2, 0), await scene.Run());
        // One batch for every alert, each ticker once.
        Assert.Equal(["TEST3"], Assert.Single(scene.Quotes.Asked));

        var notice = Assert.Single(await scene.Notices());
        Assert.Matches("^[a-zA-Z0-9_-]{1,128}$", notice.Id);
        Assert.Equal($"one_{Armed.ToUnixTimeMilliseconds()}", notice.Id);
        Assert.Equal(["alertId", "body", "createdAt", "kind", "ownerId", "price", "readAt", "ticker", "title", "tradedAt"], notice.ToDictionary().Keys.Order());
        Assert.Equal("A", notice.GetValue<string>("ownerId"));
        Assert.Equal("above_price", notice.GetValue<string>("kind"));
        Assert.Equal("one", notice.GetValue<string>("alertId"));
        Assert.Equal("TEST3 acima de R$ 40,00", notice.GetValue<string>("title"));
        Assert.Equal("R$ 40,12 às 14:35. Cotação com 15 min de atraso.", notice.GetValue<string>("body"));
        Assert.Equal(40.12, notice.GetValue<double>("price"));
        Assert.Equal(Trading.AddMinutes(-15), notice.GetValue<Timestamp>("tradedAt").ToDateTimeOffset());
        Assert.Null(notice.GetValue<object?>("readAt"));

        var fired = await alert.GetSnapshotAsync();
        Assert.False(fired.GetValue<bool>("active"));
        Assert.Equal(40.12, fired.GetValue<double>("firedValue"));
        Assert.Equal(Trading, fired.GetValue<Timestamp>("lastFiredAt").ToDateTimeOffset());
        // What the app wrote stays, and the rules admit no other field.
        Assert.Equal(Armed, fired.GetValue<Timestamp>("updatedAt").ToDateTimeOffset());
        Assert.Equal(10, fired.ToDictionary().Count);

        var (message, tokens) = Assert.Single(scene.Push.Sent);
        Assert.Equal(["token-browser", "token-phone"], tokens.Order());
        Assert.Equal(("one", "TEST3", notice.Id), (message.AlertId, message.Ticker, message.NoticeId));
        Assert.Equal(3, (await scene.Db.Collection("users/A/devices").GetSnapshotAsync()).Count);

        Assert.Equal(new AlertsEvaluation(1, 0, 0, 0), await scene.Next());
        Assert.Single(await scene.Notices());

        // The owner arms it again on the same day, with another target.
        await scene.Alert("one", "above_price", 40.1, armed: scene.Clock.Now);
        Assert.Equal(1, (await scene.Next()).Fired);
        Assert.Equal(2, (await scene.Notices()).Count);
    }

    [IntegrationTheory("FIRESTORE_EMULATOR_HOST", Emulator)]
    [InlineData(null, false)]
    [InlineData("off", false)]
    [InlineData("on", true)]
    [InlineData("unreadable", true)]
    public async Task WithTheStreetModeOnThePushIsDiscreetAndTheNoticeIsWhole(string? mode, bool hidden)
    {
        var scene = new Scene();
        if (mode != null) await scene.Street(mode == "on");
        // The mode of one owner says nothing of another.
        await scene.Street(!hidden, "B");
        foreach (var owner in new[] { "A", "B" })
        {
            await scene.Alert("price", "above_price", 40, owner: owner);
            await scene.Alert("income", "dividend_announced", 0, owner: owner);
            await scene.Device(owner, "android", owner);
        }
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        await scene.Events(Income("a", "2027-03-10", 0.52, new(2027, 1, 5)));
        var street = mode == "unreadable" ? new NamedAlertStore(new RefusedFirestore().Db) : null;
        for (var run = 0; run < 2; run++, scene.Clock.Now = Evening)
        {
            var result = (await scene.Evaluate(new NamedAlertStore(scene.Db), NullLogger<AlertsWorker>.Instance, street)).Value!;
            Assert.Equal((2, 2, 0), (result.Fired, result.Pushed, result.Failed));
        }

        foreach (var (owner, discreet) in new[] { ("A", hidden), ("B", !hidden || mode == "unreadable") })
        {
            var notices = (await scene.Notices(owner)).ToDictionary(n => n.GetValue<string>("alertId"));
            Assert.Equal(("TEST3 acima de R$ 40,00", "R$ 40,12 às 14:35. Cotação com 15 min de atraso.", "TEST3"), Text(notices["price"]));
            Assert.Equal(("TEST3 anunciou JCP", "TEST3 anunciou JCP de R$ 0,52 por ação, pagamento em 20/03.", "TEST3"), Text(notices["income"]));
            foreach (var (alert, notice) in notices)
            {
                var (title, body, ticker) = Text(notice);
                var expected = discreet ? new PushMessage(alert == "income" ? "Há provento novo" : "Um alerta seu disparou", "Abra o app para ver.", alert, null, notice.Id)
                    : new PushMessage(title, body, alert, ticker, notice.Id);
                // The ids are the same for both owners, and the token tells whose message it is.
                Assert.Equal(expected, Assert.Single(scene.Push.Sent, s => s.Tokens.Single() == "token-" + owner && s.Message.AlertId == alert).Message);
            }
        }
        Assert.Equal(4, scene.Push.Sent.Count);

        static (string, string, string) Text(DocumentSnapshot n) => (n.GetValue<string>("title"), n.GetValue<string>("body"), n.GetValue<string>("ticker"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task TheStreetModeIsOfItsOwnerAndIsKeptForAWhile()
    {
        var scene = new Scene();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 512 });
        NamedStreetModeReader Reader(IMemoryCache kept) => new(new NamedAlertStore(scene.Db), kept, NullLogger<NamedStreetModeReader>.Instance);
        async Task<bool?> Fresh()
        {
            using var other = new MemoryCache(new MemoryCacheOptions { SizeLimit = 512 });
            return await Reader(other).IsOnAsync("A", default);
        }
        var street = scene.Db.Document("users/A/safety/street");

        Assert.Equal(false, await Fresh());
        await scene.Street(false);
        Assert.Equal(false, await Fresh());
        await scene.Street(true);
        Assert.Equal(true, await Fresh());
        Assert.Equal(true, await Reader(cache).IsOnAsync("A", default));
        Assert.Equal(false, await Reader(cache).IsOnAsync("B", default));

        await street.UpdateAsync("ownerId", "B");
        Assert.Equal(false, await Fresh());
        Assert.Equal(true, await Reader(cache).IsOnAsync("A", default));
        // What is there and says neither on nor off cannot be read.
        await street.SetAsync(new { ownerId = "A", enabled = "no" });
        Assert.Null(await Fresh());
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task TheSameWindowReturnsTheReceiptWithoutEvaluatingAgain()
    {
        var scene = new Scene();
        await scene.Alert("one", "above_price", 40);
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        Assert.Equal(await scene.Run(), await scene.Run());
        Assert.Single(scene.Quotes.Asked);
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AnOldPriceADayWithoutASessionAndAClosedMarketFireNothing()
    {
        var scene = new Scene();
        await scene.Alert("one", "above_price", 40);
        scene.Quotes.Prices["TEST3"] = (40.12, 9, false);
        Assert.Equal(new AlertsEvaluation(1, 0, 0, 0), await scene.Run());

        scene.Quotes.Prices["TEST3"] = (40.12, 9, true);
        scene.Market.Holiday = true;
        Assert.Equal(new AlertsEvaluation(0, 0, 0, 0), await scene.Next());
        scene.Market.Holiday = false;
        scene.Clock.Now = Evening;
        Assert.Equal(new AlertsEvaluation(0, 0, 0, 0), await scene.Run());
        Assert.Single(scene.Quotes.Asked);
        Assert.Empty(await scene.Notices());
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AMoveOfTheDayFiresOnceASessionEvenIfTheNoticeIsDeleted()
    {
        var scene = new Scene();
        var alert = await scene.Alert("up", "day_up_pct", 5);
        scene.Quotes.Prices["TEST3"] = (42, 5.5, true);
        Assert.Equal(1, (await scene.Run()).Fired);
        var notice = Assert.Single(await scene.Notices());
        Assert.Equal("up_20270105", notice.Id);
        Assert.Equal(42, notice.GetValue<double>("price"));
        Assert.Equal(5.5, (await alert.GetSnapshotAsync()).GetValue<double>("firedValue"));
        Assert.True((await alert.GetSnapshotAsync()).GetValue<bool>("active"));
        await notice.Reference.DeleteAsync();
        Assert.Equal(0, (await scene.Next()).Fired);
        scene.Clock.Now = Trading.AddDays(1);
        Assert.Equal(1, (await scene.Run()).Fired);
        Assert.Equal("up_20270106", Assert.Single(await scene.Notices()).Id);
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task ThePriceToBookUsesThePriceOfNow()
    {
        var scene = new Scene();
        var alert = await scene.Alert("book", "pvp_below", 0.95, "TEST11");
        scene.Quotes.Prices["TEST11"] = (9.4, 0, true);
        Assert.Equal(0, (await scene.Run()).Fired);
        scene.Market.Book = 10;
        Assert.Equal(1, (await scene.Next()).Fired);
        Assert.Equal("TEST11 com P/VP abaixo de 0,95", Assert.Single(await scene.Notices()).GetValue<string>("title"));
        Assert.Equal(0.94, (await alert.GetSnapshotAsync()).GetValue<double>("firedValue"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AnAnnouncedIncomeFiresOnceForEachEvent()
    {
        var scene = new Scene();
        await scene.Alert("income", "dividend_announced", 0);
        var today = new DateOnly(2027, 1, 5);
        await scene.Events(Income("old", "2026-12-20", 0.4, new(2026, 12, 10)), Income("undated", "2027-03-01", 0.3, null),
            Income("a", "2027-03-10", 0.52, today), Income("split", "2027-03-10", 0, today, "split"));
        // With the exchange open there is only the price to look at.
        Assert.Equal(new AlertsEvaluation(0, 0, 0, 0), await scene.Run());

        scene.Clock.Now = Evening;
        Assert.Equal(new AlertsEvaluation(1, 1, 0, 0), await scene.Run());
        var notice = Assert.Single(await scene.Notices());
        Assert.Equal("dividend_announced", notice.GetValue<string>("kind"));
        Assert.Equal("TEST3 anunciou JCP", notice.GetValue<string>("title"));
        Assert.Equal("TEST3 anunciou JCP de R$ 0,52 por ação, pagamento em 20/03.", notice.GetValue<string>("body"));
        Assert.Null(notice.GetValue<object?>("price"));
        Assert.Null(notice.GetValue<object?>("tradedAt"));

        // The owner deletes the notice, and another source writes the same event again.
        await notice.Reference.DeleteAsync();
        await scene.Events(Income("a-b3", "2027-03-11", 0.5201, today));
        Assert.Equal(0, (await scene.Next()).Fired);
        // Another one, announced on the same day and collected later.
        await scene.Events(Income("a-b3", "2027-03-11", 0.5201, today), Income("b", "2027-03-11", 0.8, today, "dividend", null));
        scene.Clock.Now = Evening.AddDays(1);
        Assert.Equal(1, (await scene.Run()).Fired);
        Assert.Equal("TEST3 anunciou dividendo", Assert.Single(await scene.Notices()).GetValue<string>("title"));
        Assert.True((await scene.Db.Document("users/A/priceAlerts/income").GetSnapshotAsync()).GetValue<bool>("active"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AnInvalidTokenIsForgottenAndAFailureKeepsTheNotice()
    {
        var scene = new Scene();
        await scene.Alert("one", "above_price", 40);
        await scene.Device("old");
        await scene.Device("good");
        scene.Push.Gone.Add("token-old");
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        Assert.Equal(new AlertsEvaluation(1, 1, 1, 0), await scene.Run());
        Assert.Equal("good", Assert.Single((await scene.Db.Collection("users/A/devices").GetSnapshotAsync()).Documents).Id);

        scene.Push.Down = true;
        await scene.Alert("two", "above_price", 40);
        Assert.Equal(new AlertsEvaluation(1, 1, 0, 1), await scene.Next());
        Assert.Equal(2, (await scene.Notices()).Count);
        Assert.Single((await scene.Db.Collection("users/A/devices").GetSnapshotAsync()).Documents);
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task OnlyTheFiftyOldestAreEvaluatedAndTheLimitIsToldOnce()
    {
        var scene = new Scene();
        for (var i = 0; i < 52; i++) await scene.Alert($"a{i:00}", "above_price", 40, armed: Armed.AddMinutes(-i));
        await scene.Alert("other", "above_price", 40, owner: "B");
        Assert.Equal(51, (await scene.Run()).Evaluated);
        var limit = Assert.Single(await scene.Notices());
        Assert.Equal(("alerts_limit", "alert_limit"), (limit.Id, limit.GetValue<string>("kind")));
        Assert.Empty(await scene.Notices("B"));
        await limit.Reference.DeleteAsync();
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        Assert.Equal(51, (await scene.Next()).Fired);
        // The two newest wait, and who deleted the notice of the limit does not get it again.
        Assert.Equal(["a00", "a01"], (await scene.Db.Collection("users/A/priceAlerts").WhereEqualTo("active", true).GetSnapshotAsync()).Documents.Select(d => d.Id).Order());
        Assert.DoesNotContain(await scene.Notices(), n => n.Id == "alerts_limit");
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AnOwnerKeepsTheLastTwoHundredNotices()
    {
        var scene = new Scene();
        var batch = scene.Db.StartBatch();
        for (var i = 0; i < 203; i++) batch.Set(scene.Db.Document($"users/A/notices/n{i:000}"), new { ownerId = "A", createdAt = Armed.AddMinutes(i).UtcDateTime });
        await batch.CommitAsync();
        await scene.Alert("one", "above_price", 40);
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        await scene.Run();
        var ids = (await scene.Notices()).Select(n => n.Id).Order().ToArray();
        Assert.Equal(200, ids.Length);
        Assert.Equal("n004", ids[0]);
        Assert.Contains(ids, id => id.StartsWith("one_", StringComparison.Ordinal));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AnAlertEditedMeanwhileWaitsAndOneOfAnotherOwnerIsIgnored()
    {
        var scene = new Scene();
        var alert = await scene.Alert("one", "above_price", 40);
        await scene.Alert("forged", "above_price", 40, ownerField: "B");
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        scene.Quotes.Meanwhile = () => alert.UpdateAsync("targetValue", 60);
        Assert.Equal(new AlertsEvaluation(1, 0, 0, 0), await scene.Run());
        Assert.Empty(await scene.Notices());
        Assert.True((await alert.GetSnapshotAsync()).GetValue<bool>("active"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task ARehearsalCountsWithoutWritingOrSending()
    {
        var scene = new Scene("rehearsal");
        var alert = await scene.Alert("one", "above_price", 40);
        await scene.Device("browser");
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        Assert.Equal(new AlertsEvaluation(1, 1, 0, 0), await scene.Run());
        Assert.Empty(await scene.Notices());
        Assert.Empty(scene.Push.Sent);
        Assert.True((await alert.GetSnapshotAsync()).GetValue<bool>("active"));
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task EachSavedNoticeIsOneEventWithWhatBecameOfThePush()
    {
        var events = new RecordedEvents();
        var scene = new Scene { Measured = events };
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        const string whole = "server_job_completed alerts_evaluate ok", part = "server_job_completed alerts_evaluate partial";

        await scene.Alert("one", "above_price", 40);
        await scene.Alert("far", "above_price", 50);
        await scene.Run();
        Assert.Equal(["notice_sent price TEST3 no_device", whole], events.Take());

        await scene.Device("browser");
        await scene.Alert("two", "above_price", 40);
        await scene.Alert("other", "above_price", 40, owner: "B");
        await scene.Next();
        Assert.Equal(["A", "B"], events.Sent.Where(e => e.Account != null).Select(e => e.Account).Order());
        Assert.Equal(["notice_sent price TEST3 no_device", "notice_sent price TEST3 sent", whole], events.Take());

        // Nothing fires, and the routine ran.
        await scene.Next();
        Assert.Equal([whole], events.Take());

        scene.Push.Down = true;
        await scene.Alert("three", "above_price", 40);
        await scene.Next();
        Assert.Equal(["notice_sent price TEST3 refused", part], events.Take());

        // The failure of the sender is not of the notice: it is saved and told.
        (scene.Push.Down, scene.Push.Broken) = (false, true);
        await scene.Alert("four", "above_price", 40);
        await scene.Next();
        Assert.Equal(["notice_sent price TEST3 refused", part], events.Take());
        Assert.Equal(4, (await scene.Notices()).Count);

        // Two incomes in one write are two notices.
        scene.Push.Broken = false;
        scene.Clock.Now = Evening;
        await scene.Alert("income", AlertRules.Income, 0);
        await scene.Events(Income("a", "2027-03-10", 0.5271, new(2027, 1, 5)), Income("b", "2027-03-11", 0.6382, new(2027, 1, 5)));
        Assert.Equal(2, (await scene.Run()).Fired);
        foreach (var text in new[] { "0.52", "0,52", "anunciou", "R$", "Cota", "\"A\"" })
            Assert.DoesNotContain(text, string.Join('|', events.Sent.Select(e => System.Text.Json.JsonSerializer.Serialize(e.Parameters))));
        Assert.Equal(["notice_sent income TEST3 sent", "notice_sent income TEST3 sent", whole], events.Take());
    }

    [IntegrationFact("FIRESTORE_EMULATOR_HOST", Emulator)]
    public async Task AReceiptARehearsalAndALostWindowTellNothingAndAFailureTellsItsType()
    {
        var events = new RecordedEvents();
        var scene = new Scene { Measured = events };
        await scene.Run();
        events.Take();
        // The receipt of the same window: nothing ran.
        await scene.Run();
        Assert.Empty(events.Sent);

        scene.Clock.Now = scene.Clock.Now.AddMinutes(5);
        foreach (var slot in (await scene.Db.Collection("jobSlots").GetSnapshotAsync()).Documents)
            await slot.Reference.UpdateAsync("until", DateTime.UtcNow.AddMinutes(4));
        await Assert.ThrowsAsync<JobUnavailableException>(scene.Run);
        Assert.Empty(events.Sent);

        var refused = new Scene { Measured = events };
        await Assert.ThrowsAsync<RpcException>(() => refused.Evaluate(new NamedAlertStore(FirestoreDb.Create("demo-refused", new Refusing("synthetic message"))), new Logs()));
        Assert.DoesNotContain("synthetic", events.Everything);
        Assert.Equal(["server_job_failed alerts_evaluate RpcException"], events.Take());

        var rehearsal = new Scene("rehearsal") { Measured = events };
        rehearsal.Quotes.Prices["TEST3"] = (40.12, 2, true);
        await rehearsal.Alert("one", "above_price", 40);
        Assert.Equal(1, (await rehearsal.Run()).Fired);
        Assert.Empty(events.Sent);
    }

    [IntegrationTheory("FIRESTORE_EMULATOR_HOST", Emulator)]
    [InlineData("broken", null)]
    [InlineData("off", false)]
    [InlineData("on", true)]
    public async Task TheMeasurementChangesNeitherTheNoticeNorTheAnswer(string mode, bool? enabled)
    {
        var scene = new Scene();
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 512 });
        var google = new Collector();
        scene.Measured = mode == "broken" ? new RecordedEvents { Broken = true } : new GaMeasurementSender(new StubHttpClientFactory(google),
            new AnalyticsConsent(new NamedAlertStore(scene.Db), cache, NullLogger<AnalyticsConsent>.Instance), new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["GA_MEASUREMENT_ID"] = "G-SYNTHETIC", ["GA_API_SECRET"] = "synthetic" }).Build(), NullLogger<GaMeasurementSender>.Instance);
        if (enabled is { } choice) await scene.Db.Document("users/A").SetAsync(new { analyticsEnabled = choice });
        await scene.Alert("one", "above_price", 40);
        await scene.Device("browser");
        scene.Quotes.Prices["TEST3"] = (40.12, 2, true);
        Assert.Equal(new AlertsEvaluation(1, 1, 1, 0), await scene.Run());
        Assert.Single(await scene.Notices());
        Assert.Single(scene.Push.Sent);
        // The routine belongs to nobody, and is told either way.
        Assert.Equal(enabled == null ? 0 : 1, google.Bodies.Count(b => b.Contains("server_job_completed")));
        Assert.Equal(enabled == true ? 1 : 0, google.Bodies.Count(b => b.Contains("notice_sent")));
    }

    private sealed class Collector : HttpMessageHandler
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Bodies = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            return new(System.Net.HttpStatusCode.NoContent);
        }
    }
}
