using System.Net;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Infrastructure.Settings;
using CompreiNoTopo.Tests.Infrastructure;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class AiSettingsTests
{
    private const string Primary = "gemini-4-hydrogen", Reserve = "gemini-3.5-flash-lite";
    private const string Asked = "PRIVATE_QUESTION", Answered = "PRIVATE_ANSWER";
    private readonly MemorySettingsStore _store = new();
    private readonly ManualClock _clock = new();
    private readonly PlatformSettings _settings;
    private readonly Usage _usage = new();
    private readonly Models _models = new();
    private readonly GeminiAiService _ai;

    public AiSettingsTests()
    {
        _settings = new PlatformSettings(_store, _ => null, _clock, NullLogger<PlatformSettings>.Instance);
        _ai = new(_models, () => "stub", null, _settings, _usage, _clock);
    }

    private sealed class Usage : IAiUsageReader
    {
        public List<AiUsageEntry> Entries { get; } = [];
        public Func<Task>? Fails;
        public Task RecordAsync(IReadOnlyList<AiUsageEntry> entries, CancellationToken ct)
        {
            if (Fails is { } fails) return fails();
            Entries.AddRange(entries);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<AiUsageDay>> ReadAsync(int days, CancellationToken ct) => Task.FromResult<IReadOnlyList<AiUsageDay>>([]);
    }

    private sealed class Models : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Asked { get; } = [];
        public string LastBody { get; private set; } = "";
        public HashSet<string> Busy { get; } = [];
        public string? Text { get; set; }
        public object? Tokens { get; set; } = new { promptTokenCount = 100, candidatesTokenCount = 20, thoughtsTokenCount = 5 };
        public HttpClient CreateClient(string name) => new(this, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = await request.Content!.ReadAsStringAsync(ct);
            var model = request.RequestUri!.Segments[^1].Split(':')[0];
            Asked.Add(model);
            if (Busy.Contains(model)) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            var text = Text ?? PrivateInsightsTests.Provider.Valid(Answered);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    candidates = new[] { new { content = new { parts = new[] { new { text } } } } },
                    usageMetadata = Tokens
                }))
            };
        }
    }

    /// As another administrator would save it, seen after the photo is due.
    private Task Save(string key, object value) => _settings.ChangeAsync(_clock, () => _store.Set(key, value));

    private Task<object> Brief() => _ai.GenerateMarketBriefingAsync(PrivateInsightsTests.Brief(Asked, 90), default);

    [Fact]
    public async Task AnotherPrimaryModelIsUsedInTheNextCallWithTheSameReserve()
    {
        await Brief();
        await Save("ai.primaryModel", "gemini-5-pro");
        await Brief();
        _models.Busy.Add("gemini-5-pro");
        await Brief();
        Assert.Equal([Primary, "gemini-5-pro", "gemini-5-pro", Reserve], _models.Asked);
        Assert.Equal("gemini-5-pro", JsonSerializer.SerializeToElement(_ai.GetStatus()).GetProperty("primaryModel").GetString());
    }

    [Fact]
    public async Task AModelSavedWhileAReadIsInFlightIsUsedInTheNextCall()
    {
        var (taken, end) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _store.Taken = () => { taken.TrySetResult(); return end.Task; };
        // The call starts a read and does not wait for it.
        await Brief();
        await taken.Task;
        var saving = Save("ai.primaryModel", "gemini-5-pro");
        end.SetResult();
        await saving;
        await Brief();
        Assert.Equal([Primary, "gemini-5-pro"], _models.Asked);
    }

    [Fact]
    public async Task ANameOutOfFormatInTheDocumentNeverReachesTheAddress()
    {
        await Save("ai.primaryModel", "gemini-x/../../other?key=1");
        await Brief();
        Assert.Equal([Primary], _models.Asked);
    }

    [Fact]
    public async Task ThePauseLastsWhatIsConfiguredAndIsOfOneModelOnly()
    {
        await Save("ai.pauseSeconds", 120m);
        _models.Busy.Add(Primary);
        await Brief();
        Assert.True(_ai.IsPrimaryInCooldown);
        _clock.Now += TimeSpan.FromSeconds(119);
        await Brief();
        Assert.Equal([Primary, Reserve, Reserve], _models.Asked);
        _clock.Now += TimeSpan.FromSeconds(2);
        await Brief();
        Assert.Equal([Primary, Reserve], _models.Asked[3..]);
        // The administrator changes the model because it is busy: the new one does not wait.
        await Save("ai.primaryModel", "gemini-5-pro");
        await Brief();
        Assert.Equal("gemini-5-pro", _models.Asked[^1]);
    }

    [Fact]
    public async Task TheLimitsOfTheInputAreTheConfiguredOnes()
    {
        await Save("ai.maxHeadlines", 1m);
        await Save("ai.maxTickers", 2m);
        await Brief();
        Assert.Contains("BBB3", _models.LastBody);
        Assert.DoesNotContain("CCC3", _models.LastBody);
        Assert.DoesNotContain("Outra", _models.LastBody);

        await Save("ai.maxSheets", 9m);
        await Save("ai.maxColumns", 5m);
        var sheets = Enumerable.Range(1, 10).Select(i => new ImportSheetSample("Sheet " + i, [.. Enumerable.Range(1, 6).Select(c => $"Column{c}")], 1, [])).ToList();
        _models.Text = """{"sheets":[{"sheetName":"Planilha 9"}]}""";
        var result = JsonSerializer.SerializeToElement(await _ai.AnalyzeImportAsync(new("f", "csv", sheets, false), default));
        Assert.Equal(9, result.GetProperty("coverage").GetProperty("sheets").GetInt32());
        Assert.Equal("Sheet 9", result.GetProperty("proposal").GetProperty("sheets")[0].GetProperty("sheetName").GetString());
        Assert.Contains("Column5", _models.LastBody);
        Assert.DoesNotContain("Column6", _models.LastBody);
        // One that was not sent is not accepted back.
        _models.Text = """{"sheets":[{"sheetName":"Planilha 10"}]}""";
        await Assert.ThrowsAsync<GeminiApiException>(() => _ai.AnalyzeImportAsync(new("f", "csv", sheets, false), default));
        Assert.Equal(new("analyze-import", Primary, 1, 0, 1, 100, 25), _usage.Entries[^1]);
    }

    [Fact]
    public async Task ACallWithTheReserveCountsOneFallback()
    {
        await Brief();
        Assert.Equal([new("market-briefing", Primary, 1, 0, 0, 100, 25)], _usage.Entries);
        _usage.Entries.Clear();
        _models.Busy.Add(Primary);
        await _ai.AnalyzeAssetAsync(new("TEST", "Teste", "Stocks EUA", null, 10, "USD", null, null, null, null, false), default);
        Assert.Equal([new("analyze-asset", Primary, 1, 0, 1, null, null), new("analyze-asset", Reserve, 1, 1, 0, 100, 25)], _usage.Entries);
    }

    [Fact]
    public async Task ARefusedAnswerIsAFailureWithItsTokensAndIsNeverReplaced()
    {
        _models.Text = "{}";
        Assert.Equal(502, (await Assert.ThrowsAsync<GeminiApiException>(Brief)).StatusCode);
        Assert.Equal([new("market-briefing", Primary, 1, 0, 1, 100, 25)], _usage.Entries);
        _usage.Entries.Clear();
        (_models.Text, _models.Tokens) = (null, null);
        await Brief();
        Assert.Equal([new("market-briefing", Primary, 1, 0, 0, null, null)], _usage.Entries);
        _usage.Entries.Clear();
        _models.Busy.UnionWith([Primary, Reserve]);
        await Assert.ThrowsAsync<GeminiApiException>(Brief);
        Assert.Equal([new("market-briefing", Primary, 1, 0, 1, null, null), new("market-briefing", Reserve, 2, 1, 2, null, null)], _usage.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheAnalysisDoesNotDependOnTheCount(bool hangs)
    {
        _usage.Fails = hangs ? () => new TaskCompletionSource().Task : () => throw new FirestoreUnavailableException("offline");
        var briefing = JsonSerializer.SerializeToElement(await Brief().WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("briefing");
        Assert.Equal(Answered, briefing.GetProperty("headline").GetString());
    }

    [Fact]
    public async Task NoTextSentOrReceivedIsStored()
    {
        await Brief();
        Assert.Contains(Asked, _models.LastBody);
        var stored = FirestoreAiUsage.Payload(new(2026, 12, 31), _usage.Entries);
        Assert.Equal(["day", "routes", "updatedAt"], stored.Keys.Order());
        Assert.Equal("2026-12-31", stored["day"]);
        var (route, models) = Assert.Single((Dictionary<string, object>)stored["routes"]);
        var (model, counts) = Assert.Single((Dictionary<string, object>)models);
        Assert.Equal(("market-briefing", Primary), (route, model));
        // Every leaf is an addition of a number.
        var leaves = (Dictionary<string, object>)counts;
        Assert.Equal(["calls", "failures", "fallbacks", "outputTokens", "promptTokens"], leaves.Keys.Order());
        Assert.DoesNotContain(leaves.Values, v => v is string or System.Collections.IEnumerable);
        var entry = JsonSerializer.Serialize(_usage.Entries);
        Assert.DoesNotContain("PRIVATE_", entry);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealDocumentAddsUpAndKeepsNinetyDays()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-ai-usage-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var usage = new FirestoreAiUsage(new FirestoreDbFactory(db), _clock);
        var days = db.Collection("market").Document("shared").Collection("usage").Document("ai").Collection("days");
        // The 89 days before today stay, and the 12 before them go, ten at a time.
        var batch = db.StartBatch();
        for (var i = 1; i <= 101; i++)
        {
            var day = _clock.Now.AddDays(-i).ToString("yyyy-MM-dd");
            batch.Set(days.Document(day), new Dictionary<string, object> { ["day"] = day });
        }
        await batch.CommitAsync();

        var first = new AiUsageEntry("market-briefing", Primary, 1, 0, 1, null, null);
        var second = new AiUsageEntry("market-briefing", Reserve, 1, 1, 0, 100, 25);
        await usage.RecordAsync([first, second], default);
        Assert.Equal(92, (await days.GetSnapshotAsync()).Count);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => usage.RecordAsync([second, second with { Route = "analyze-asset" }], default)));
        Assert.Equal(90, (await days.GetSnapshotAsync()).Count);

        var today = Assert.Single(await usage.ReadAsync(1, default));
        Assert.Equal("2026-12-31", today.Day);
        Assert.Equal([new("analyze-asset", Reserve, 4, 4, 0, 400, 100), new("market-briefing", Reserve, 5, 5, 0, 500, 125), first], today.Entries);
        var all = await usage.ReadAsync(90, default);
        Assert.Equal((90, "2026-10-03", "2026-12-31"), (all.Count, all[0].Day, all[^1].Day));
    }
}
