using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Ai;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Infrastructure;
using CompreiNoTopo.Tests.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Provider = CompreiNoTopo.Tests.Infrastructure.PrivateInsightsTests.Provider;

namespace CompreiNoTopo.Tests.Insights;

/// The host with the real routes, use cases and service of Gemini. Only the provider, the portfolio and the public data are
/// simulated. Synthetic tickers and numbers only.
internal sealed class GenerationApp : IDisposable
{
    public const string A = "user@test.com", B = "admin@test.com", Ai = "/api/v1/ai";
    public const string Weight = "asset_weight:ABCD3:2027T1", Drift = "class_drift:Ações BR:2027T1";
    public static readonly string[] Routes = ["/letters", "/explanations", "/theses/ABCD3/check", "/earnings-notes/ABCD3"];

    private readonly WebApplicationFactory<Program> _root = new();
    private readonly WebApplicationFactory<Program> _host;
    private readonly MemorySettingsStore _settings = new();
    public Provider Provider { get; }
    public InsightRoutesTests.Logs Logs { get; } = new();
    public IInsightStore Store { get; }
    public Portfolio Book { get; } = new();
    public Public Data { get; } = new();
    public List<AiUsageEntry> Usage { get; } = [];
    /// What the model answers, by route.
    public Dictionary<string, JsonObject> Answers { get; } = Routes.ToDictionary(r => r, Good);

    public GenerationApp(FirestoreDbFactory? real = null, params (string Key, object Value)[] settings)
    {
        Provider = new() { Reply = body => Answers[RouteOf(body)].ToJsonString() };
        foreach (var (key, value) in settings.Prepend(("limits.rate.aiPerMinute", 120m))) _settings.Set(key, value);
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
                services.AddSingleton(sp => new GeminiAiService(Provider, () => "stub", sp.GetRequiredService<ILogger<GeminiAiService>>(),
                    sp.GetRequiredService<ISettings>(), new Counter(Usage)));
                services.AddSingleton(Store);
                services.AddSingleton<ISharedNotes>(real is null ? new MemoryNotes() : new FirestoreSharedNotes(real));
                services.AddSingleton<IPortfolioOverview>(Book);
                services.AddSingleton<IFinancialStatementsReader>(Data);
                services.AddSingleton<IRealEstateFundReader>(Data);
                services.AddSingleton<IAiBudget>(sp =>
                {
                    var view = sp.GetRequiredService<ISettings>();
                    return real is null ? new MemoryBudget(() => view.Int("ai.dailyPerOwner"), () => view.Int("ai.dailyTotal"))
                        : new FirestoreAiBudget(real, view, TimeProvider.System);
                });
            });
        });
    }

    public static JsonObject Good(string route) => JsonNode.Parse(route switch
    {
        "/letters" => $$"""{"opening":"A semana mudou pouco.","items":[{"findingId":"{{Weight}}","text":"ABCD3 ocupa 31,5% da carteira."}],"closing":"Observe o peso."}""",
        "/explanations" => """{"text":"ABCD3 responde por 44% da renda."}""",
        "/theses/ABCD3/check" => """{"verdict":"standing","reason":"A margem de 12% sustenta a tese."}""",
        _ => """{"headline":"Receita maior","changes":["A receita cresceu 10%.","O lucro subiu.","A margem ficou em 12%."],"watch":"A margem."}"""
    })!.AsObject();

    /// Puts the text in one field of the answer of the route.
    public static JsonObject Broken(string route, string text)
    {
        var answer = Good(route);
        switch (route)
        {
            case "/letters": answer["items"]![0]!["text"] = text; break;
            case "/explanations": answer["text"] = text; break;
            case "/theses/ABCD3/check": answer["reason"] = text; break;
            default: answer["changes"]![1] = text; break;
        }
        return answer;
    }

    public static object? Body(string route) => route switch
    {
        "/letters" => new { findings = new[] { Finding() } },
        "/explanations" => new { question = "income_sources", revision = 3, facts = new { topAssets = new[] { "ABCD3" }, asset1Pct = 44 } },
        "/theses/ABCD3/check" => new { },
        _ => null
    };

    public static object Finding(string id = Weight, string kind = "asset_weight", string subject = "ABCD3", object? metrics = null) =>
        new { id, kind, subject, metrics = metrics ?? new { pct = 31.47, limit = 25 } };

    private static string RouteOf(string body)
    {
        var properties = JsonNode.Parse(body)!["generationConfig"]!["responseSchema"]!["properties"]!.AsObject();
        return properties.ContainsKey("opening") ? Routes[0] : properties.ContainsKey("text") ? Routes[1] : properties.ContainsKey("verdict") ? Routes[2] : Routes[3];
    }

    public static string Prompt(string body) => JsonNode.Parse(body)!["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
    /// The last line of the prompt.
    public JsonObject Sent() =>
        JsonNode.Parse(Prompt(Provider.Requests[^1]).Split('\n')[^1])!.AsObject();

    public async Task<(HttpStatusCode Status, JsonElement Body)> Ask(string? who, string route, object? body, HttpMethod? method = null)
    {
        using var client = _host.CreateClient();
        if (who is not null) client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(who, false));
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, Ai + route) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> Ask(string who, string route) => Ask(who, route, Body(route));

    public async Task Thesis(string who, string ticker = "ABCD3", string text = "Fica pela margem.") =>
        Xunit.Assert.Equal(HttpStatusCode.OK, (await Ask(who, "/theses/" + ticker, new { text }, HttpMethod.Put)).Status);

    public async Task<int> Used(string who) => (await Ask(who, "/budget", null, HttpMethod.Get)).Body.GetProperty("used").GetInt32();

    public void Dispose()
    {
        _host.Dispose();
        _root.Dispose();
        Provider.Dispose();
    }

    private sealed class Counter(List<AiUsageEntry> all) : IAiUsageReader
    {
        public Task RecordAsync(IReadOnlyList<AiUsageEntry> entries, CancellationToken ct)
        {
            lock (all) all.AddRange(entries);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<AiUsageDay>> ReadAsync(int days, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class MemoryNotes : ISharedNotes
    {
        private readonly Dictionary<string, EarningsNote> _all = [];
        public Task<EarningsNote?> ReadAsync(string ticker, CancellationToken ct) => Task.FromResult(_all.GetValueOrDefault(ticker));
        public Task SaveAsync(EarningsNote note, CancellationToken ct) => Task.FromResult(_all[note.Ticker] = note);
    }

    /// Everyone holds the same, with amounts that must not leave. One position a page.
    public sealed class Portfolio : IPortfolioOverview
    {
        public long Revision = 3;
        public readonly List<(string Ticker, string Class)> Assets = [("ABCD3", "Ações BR"), ("BTC", "Cripto"), ("TEST11", "FIIs")];
        public Task<PortfolioSummaryView> ReadSummaryAsync(string owner, CancellationToken ct) =>
            Task.FromResult(new PortfolioSummaryView(owner, Revision, 0, 1, Assets.Count, 987654, 876543, 0, 0, DateTimeOffset.UtcNow));
        public Task<PortfolioPositionPage> ReadPositionsAsync(string owner, long revision, int size, string? after, CancellationToken ct)
        {
            var items = Assets.Select(a => new PortfolioAsset(a.Ticker, owner, a.Ticker, "Nome " + a.Ticker, a.Class, "Setor", "BRL", 7771, 8881, 9991, 1, 987654, 876543)).ToArray();
            return Task.FromResult(new PortfolioPositionPage(owner, revision, items.Length, items, null));
        }
        public Task<WealthDailySeries?> ReadWealthDailyAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
        public Task<PortfolioSnapshot> ReadOpeningAsync(string owner, CancellationToken ct) => throw new NotSupportedException();
    }

    /// Nine quarters up to the last one, with the revenue 10% a year up and a margin of 12%.
    public sealed class Public : IFinancialStatementsReader, IRealEstateFundReader
    {
        public DateOnly Last = new(2026, 9, 30);
        public string? Reason;
        public Dictionary<string, string> Reasons = [];

        public Task<SourceReading<CvmFinancialsPayload>> ReadAsync(string ticker, StatementPeriod period, CancellationToken ct)
        {
            Xunit.Assert.Equal(StatementPeriod.Quarterly, period);
            if (Reason is not null) return Task.FromResult(new SourceReading<CvmFinancialsPayload>(Reason));
            var rows = Enumerable.Range(0, 9).Reverse().Select(back =>
            {
                var end = new DateOnly(Last.Year, Last.Month, 1).AddMonths(1 - back * 3).AddDays(-1);
                var revenue = 54321 * Math.Pow(1.1, -back / 4.0);
                return new CvmIncomeRow(end.Year, $"{(end.Month + 2) / 3}T{end:yy}", revenue, null, revenue * .2, null, revenue * .12, 12) { EndDate = end.ToString("yyyy-MM-dd") };
            }).ToList();
            return Task.FromResult<SourceReading<CvmFinancialsPayload>>(new CvmFinancialsPayload(ticker, "Empresa Teste", null, "brapi", "",
                new(15, null, 12, 20, 1.5, null, null, null), rows, [], [], [])
            { Reasons = Reasons });
        }

        Task<SourceReading<FiiReading>> IRealEstateFundReader.ReadAsync(string ticker, CancellationToken ct) => Task.FromResult<SourceReading<FiiReading>>(
            new FiiReading(ticker, null, null, null, null, null, "brapi", "", [], null,
                [.. Enumerable.Range(1, 14).Select(i => new FiiMonth(new DateOnly(2025, 10, 1).AddMonths(i).ToString("yyyy-MM-dd"), .95, 9.5, 101, 5000))],
                null, [new("2025-03-31", 3), new("2026-09-30", 12)], [], null));
    }
}
