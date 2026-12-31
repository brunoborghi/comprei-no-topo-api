using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Domain.Services;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class SettingsHttpTests : IDisposable
{
    private const string Config = "/api/v1/admin/config";
    private const string Admin = "a@example.com", Investor = "b@example.com";
    private readonly MemorySettingsStore _store = new();
    private readonly List<IDisposable> _open = [];

    private sealed class Usage : IBrapiUsageReader
    {
        public Task<BrapiUsage> ReadUsageAsync(CancellationToken ct) =>
            Task.FromResult(new BrapiUsage(true, "2026-12-31", 42, 12000, 400_000, 500_000, "2027-01-01T00:00:00.0000000Z", null));

        public Task<BrapiUsageHistory> ReadHistoryAsync(int days, CancellationToken ct)
        {
            var today = new BrapiUsageDay("2026-12-31", new(30, 5, 4, 2, 1), new(0, 0, 0, 0, 3), 42, 12000, 0, 400_000, 500_000);
            return Task.FromResult(new BrapiUsageHistory([today with { Day = "2026-12-30", Sent = null, Refused = null, PausedMinutes = null }, today], today,
                new(400_000, 500_000, DateTimeOffset.UnixEpoch, new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        }
    }

    private sealed class Calendar : ITradingCalendar
    {
        public Task<TradingSessions> ReadAsync(DateOnly around, CancellationToken ct) => Task.FromResult(TradingSessions.Fallback);
    }

    private WebApplicationFactory<Program> Host(string? source = null)
    {
        var root = new WebApplicationFactory<Program>();
        var host = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("OAuth:JwtSecret", AdminDividendHttpTests.JwtSecret);
            builder.UseSetting("Security:AllowedEmails", $"{Admin},{Investor}");
            builder.UseSetting("Security:AdminEmails", Admin);
            if (source != null) builder.UseSetting("CONFIG_SOURCE", source);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IAccountStatus, ActiveAccount>();
                services.AddSingleton<IAiUsageReader, AiUsage>();
                services.AddSingleton<ISettingsStore>(_store);
                services.AddSingleton<IBrapiUsageReader, Usage>();
                services.AddSingleton<ITradingCalendar, Calendar>();
            });
        });
        _open.Add(host);
        _open.Add(root);
        return host;
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, bool admin = true)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(admin ? Admin : Investor, admin));
        return client;
    }

    public void Dispose() => _open.ForEach(o => o.Dispose());

    private static async Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static Task<HttpResponseMessage> Put(HttpClient client, int? revision, object changes) =>
        client.PutAsJsonAsync(Config, new { baseRevision = revision, changes });

    private static JsonElement Item(JsonElement body, string key) =>
        body.GetProperty("settings").EnumerateArray().Single(s => s.GetProperty("key").GetString() == key);

    private static string[] Fields(JsonElement item) => [.. item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    private sealed class AiUsage : IAiUsageReader
    {
        public Task RecordAsync(IReadOnlyList<AiUsageEntry> entries, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<AiUsageDay>> ReadAsync(int days, CancellationToken ct) => Task.FromResult<IReadOnlyList<AiUsageDay>>(
            [new("2026-12-31", [new("market-briefing", "gemini-4-hydrogen", days, 0, 1, 1200, null)])]);
    }

    [Fact]
    public async Task TheAdministratorSeesEveryKeyWithItsLimitsAndOrigin()
    {
        using var client = Client(Host());
        using var response = await client.GetAsync(Config);
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        var body = await Read(response);
        Assert.Equal((0, "platform"), (body.GetProperty("revision").GetInt32(), body.GetProperty("source").GetString()));
        Assert.Equal(SettingsCatalog.All.Select(s => s.Key), body.GetProperty("settings").EnumerateArray().Select(s => s.GetProperty("key").GetString()));
        var item = Item(body, "market.quote.openSeconds");
        Assert.Equal(["audience", "choices", "default", "group", "key", "max", "min", "origin", "type", "updatedAt", "updatedBy", "value"], Fields(item));
        Assert.Equal("""{"key":"market.quote.openSeconds","group":"tempos","type":"int","value":300,"default":300,"min":60,"max":900,"choices":null,"origin":"default","audience":"server","updatedBy":null,"updatedAt":null}""",
            item.GetRawText());
        Assert.Equal((0, 3600), (Item(body, "refresh.closedSeconds").GetProperty("min").GetInt32(), Item(body, "refresh.closedSeconds").GetProperty("max").GetInt32()));
        Assert.Equal(["brapi", "yahoo"], Item(body, "market.b3Primary").GetProperty("choices").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public async Task AChangeIsSavedAuditedAndUsedAtOnce()
    {
        using var client = Client(Host());
        var body = await Read(await Put(client, 0, new Dictionary<string, object?>
        {
            ["market.quote.openSeconds"] = 300,
            ["finance.cdiFallbackPct"] = 11.25,
            ["lists.defaultStrip"] = new[] { "PETR4" }
        }));
        Assert.Equal(1, body.GetProperty("revision").GetInt32());
        var item = Item(body, "market.quote.openSeconds");
        Assert.Equal((300, "platform", Admin), (item.GetProperty("value").GetInt32(), item.GetProperty("origin").GetString(), item.GetProperty("updatedBy").GetString()));
        Assert.NotNull(item.GetProperty("updatedAt").GetString());
        Assert.Equal(JsonValueKind.Null, Item(body, "brapi.dailyBudget").GetProperty("updatedBy").ValueKind);

        // Back to the default, and the history tells both.
        body = await Read(await Put(client, 1, new Dictionary<string, object?> { ["market.quote.openSeconds"] = null }));
        Assert.Equal((2, "default"), (body.GetProperty("revision").GetInt32(), Item(body, "market.quote.openSeconds").GetProperty("origin").GetString()));
        Assert.False(_store.Stored.Values.ContainsKey("market.quote.openSeconds"));
        var history = await Read(await client.GetAsync(Config + "/history?limit=1"));
        var last = Assert.Single(history.GetProperty("revisions").EnumerateArray());
        Assert.Equal(["changes", "revision", "updatedAt", "updatedBy"], Fields(last));
        Assert.Equal("""[{"key":"market.quote.openSeconds","before":300,"after":null}]""", last.GetProperty("changes").GetRawText());

        // Nothing different, nothing recorded.
        body = await Read(await Put(client, 2, new Dictionary<string, object?> { ["market.quote.openSeconds"] = null }));
        Assert.Equal((2, 2), (body.GetProperty("revision").GetInt32(), _store.History.Count));
    }

    [Fact]
    public async Task OneRefusedKeyLeavesNothingSavedAndEachErrorHasItsCode()
    {
        using var client = Client(Host());
        var body = await Read(await Put(client, 0, new Dictionary<string, object?>
        {
            ["brapi.batchSize"] = 10,
            ["market.quote.openSeconds"] = 10,
            ["market.quote.closedSeconds"] = 90000,
            ["flags.aiEnabled"] = "yes",
            ["ai.primaryModel"] = "other",
            ["lists.highlights"] = Enumerable.Range(0, 11).Select(i => "T" + i),
            ["brapi.token"] = "x"
        }), HttpStatusCode.UnprocessableEntity);
        Assert.Equal(new Dictionary<string, string?>
        {
            ["market.quote.openSeconds"] = "below_min",
            ["market.quote.closedSeconds"] = "above_max",
            ["flags.aiEnabled"] = "wrong_type",
            ["ai.primaryModel"] = "bad_format",
            ["lists.highlights"] = "too_many",
            ["brapi.token"] = "unknown_key"
        }, body.GetProperty("errors").EnumerateArray().ToDictionary(e => e.GetProperty("key").GetString()!, e => e.GetProperty("code").GetString()));
        Assert.Equal("""{"key":"market.quote.openSeconds","code":"below_min","min":60,"max":900}""",
            body.GetProperty("errors").EnumerateArray().Single(e => e.GetProperty("code").GetString() == "below_min").GetRawText());
        Assert.Equal((0, 0), (_store.Stored.Revision, _store.History.Count));
    }

    [Fact]
    public async Task KeysThatDependOnEachOtherAreCheckedTogether()
    {
        using var client = Client(Host());
        async Task<string[]> Refused(Dictionary<string, object?> changes) =>
            [.. (await Read(await Put(client, _store.Stored.Revision, changes), HttpStatusCode.UnprocessableEntity)).GetProperty("errors").EnumerateArray()
                .Select(e => e.GetProperty("key").GetString() + " " + e.GetProperty("code").GetString())];
        Assert.Equal(["brapi.quoteDailyBudget cross_check"], await Refused(new() { ["brapi.quoteDailyBudget"] = 12001 }));
        Assert.Equal(["brapi.dailyBudget cross_check"], await Refused(new() { ["brapi.dailyBudget"] = 4000 }));
        Assert.Equal(["session.b3.close cross_check"], await Refused(new() { ["session.b3.close"] = "10:00" }));
        Assert.Equal(["session.us.open cross_check"], await Refused(new() { ["session.us.open"] = "16:30" }));
        await Read(await Put(client, 0, new Dictionary<string, object?> { ["brapi.dailyBudget"] = 4000, ["brapi.quoteDailyBudget"] = 3000 }));
        // Taking one of them back to the default is a change too.
        Assert.Equal(["brapi.quoteDailyBudget cross_check"], await Refused(new() { ["brapi.quoteDailyBudget"] = null }));
    }

    [Fact]
    public async Task AnOldRevisionIsRefusedBeforeAndDuringTheWrite()
    {
        using var client = Client(Host());
        _store.Set("brapi.batchSize", 5m);
        var changes = new Dictionary<string, object?> { ["brapi.batchSize"] = 10 };
        var body = await Read(await Put(client, 0, changes), HttpStatusCode.Conflict);
        Assert.Equal(("revision_conflict", 1), (body.GetProperty("code").GetString(), body.GetProperty("revision").GetInt32()));
        _store.BeforeSave = () => { _store.BeforeSave = null; _store.Set("brapi.batchSize", 7m); };
        body = await Read(await Put(client, 1, changes), HttpStatusCode.Conflict);
        Assert.Equal(("revision_conflict", 2), (body.GetProperty("code").GetString(), body.GetProperty("revision").GetInt32()));
        Assert.Equal(7m, _store.Stored.Values["brapi.batchSize"]);
        Assert.Empty(_store.History);
    }

    [Fact]
    public async Task AnIncompleteBodyIsRefusedAndAStoreThatIsDownIsNotADefault()
    {
        using var client = Client(Host());
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(client, null, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(Config, new { baseRevision = 0 })).StatusCode);
        foreach (var query in new[] { Config + "/history?limit=0", Config + "/history?limit=101", "/api/v1/admin/usage/brapi?days=91", "/api/v1/admin/usage/ai?days=0" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(query)).StatusCode);
        _store.Down = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync(Config)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Put(client, 0, new Dictionary<string, object?> { ["brapi.batchSize"] = 10 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/config")).StatusCode);
    }

    [Fact]
    public async Task WithTheSourceInTheDeployNothingIsReadOrSaved()
    {
        _store.Set("market.quote.openSeconds", 600m);
        using var client = Client(Host("env"));
        var body = await Read(await client.GetAsync(Config));
        Assert.Equal("env", body.GetProperty("source").GetString());
        Assert.Equal(300, Item(body, "market.quote.openSeconds").GetProperty("value").GetInt32());
        body = await Read(await Put(client, 1, new Dictionary<string, object?> { ["brapi.batchSize"] = 10 }), HttpStatusCode.Conflict);
        Assert.Equal("config_from_deploy", body.GetProperty("code").GetString());
        Assert.NotEmpty(body.GetProperty("error").GetString()!);
        Assert.Equal((1, 0), (_store.Stored.Revision, _store.Reads));
    }

    [Fact]
    public async Task TheAppReceivesOnlyItsKeysAndConfirmsThemByTag()
    {
        var host = Host();
        using var client = Client(host, admin: false);
        using var response = await client.GetAsync("/api/v1/config");
        Assert.True(response.Headers.CacheControl is { Private: true, MaxAge.TotalSeconds: 60 });
        Assert.Contains("Authorization", response.Headers.Vary);
        var body = await Read(response);
        Assert.Equal(["revision", "serverTime", "sessions", "values"], Fields(body));
        var sessions = body.GetProperty("sessions");
        Assert.Equal(["b3", "crypto", "fx", "us"], Fields(sessions));
        Assert.All(sessions.EnumerateObject(), m => Assert.Equal(["nextChangeAt", "open"], Fields(m.Value)));
        Assert.Equal("""{"open":true,"nextChangeAt":null}""", sessions.GetProperty("crypto").GetRawText());
        Assert.True(sessions.GetProperty("b3").GetProperty("nextChangeAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Equal(SettingsCatalog.All.Where(s => s.Client).Select(s => s.Key).Order(StringComparer.Ordinal), Fields(body.GetProperty("values")));
        foreach (var hidden in new[] { "brapi.dailyBudget", "ai.primaryModel", "lists.discovery", "flags.bdiEnabled" })
            Assert.False(body.GetProperty("values").TryGetProperty(hidden, out _));

        using var again = new HttpRequestMessage(HttpMethod.Get, "/api/v1/config");
        again.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        using var same = await client.SendAsync(again);
        Assert.Equal(HttpStatusCode.NotModified, same.StatusCode);
        Assert.Equal(response.Headers.ETag, same.Headers.ETag);
        Assert.Empty(await same.Content.ReadAsByteArrayAsync());

        using var admin = Client(host);
        await Read(await Put(admin, 0, new Dictionary<string, object?> { ["flags.pauseImports"] = true }));
        using var changed = new HttpRequestMessage(HttpMethod.Get, "/api/v1/config");
        changed.Headers.IfNoneMatch.Add(response.Headers.ETag!);
        body = await Read(await client.SendAsync(changed));
        Assert.True(body.GetProperty("values").GetProperty("flags.pauseImports").GetBoolean());
    }

    /// The web app sends the tag itself, so the browser asks before.
    [Fact]
    public async Task TheBrowserMaySendTheTagAndReadIt()
    {
        var host = Host().WithWebHostBuilder(b => b.UseSetting("Security:CorsAllowedOrigins", "https://app.example.com"));
        _open.Add(host);
        using var client = Client(host, admin: false);
        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/v1/config");
        preflight.Headers.Add("Origin", "https://app.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization,if-none-match");
        using var allowed = await client.SendAsync(preflight);
        Assert.Contains("If-None-Match", string.Join(",", allowed.Headers.GetValues("Access-Control-Allow-Headers")));
        using var read = new HttpRequestMessage(HttpMethod.Get, "/api/v1/config");
        read.Headers.Add("Origin", "https://app.example.com");
        using var response = await client.SendAsync(read);
        Assert.Contains("ETag", response.Headers.GetValues("Access-Control-Expose-Headers"));
    }

    [Fact]
    public async Task TheBudgetOfTheHostUsesWhatWasSaved()
    {
        var host = Host();
        using var client = Client(host);
        var budget = host.Services.GetRequiredService<CompreiNoTopo.Infrastructure.Market.Brapi.BrapiBudget>();
        await Read(await Put(client, 0, new Dictionary<string, object?> { ["brapi.batchSize"] = 7, ["brapi.reconcileBudget"] = 17 }));
        Assert.Equal((7, 17), (budget.BatchSize, budget.Reconcile));
    }

    [Fact]
    public async Task UsageAndAccessAnswerInTheirFinalForm()
    {
        using var client = Client(Host());
        var brapi = await Read(await client.GetAsync("/api/v1/admin/usage/brapi"));
        Assert.Equal(["days", "monthLimit", "monthRemaining", "monthReset", "timezone", "today"], Fields(brapi));
        Assert.Equal(["2026-12-30", "2026-12-31"], brapi.GetProperty("days").EnumerateArray().Select(d => d.GetProperty("day").GetString()));
        Assert.Equal(JsonValueKind.Null, brapi.GetProperty("days")[0].GetProperty("sent").ValueKind); // not known, never zero
        var today = brapi.GetProperty("days")[1];
        Assert.Equal(["detail", "events", "history", "profile", "quote"], Fields(today.GetProperty("sent")));
        Assert.Equal("2027-01-01T00:00:00.0000000Z", brapi.GetProperty("monthReset").GetString());
        Assert.Equal(["budget", "day", "monthLimit", "monthRemaining", "pausedMinutes", "refused", "sent", "total"], Fields(today));
        Assert.Equal((42, 12000, "UTC"), (today.GetProperty("total").GetInt32(), today.GetProperty("budget").GetInt32(), brapi.GetProperty("timezone").GetString()));
        Assert.Equal(today.GetRawText(), brapi.GetProperty("today").GetRawText());

        var ai = await Read(await client.GetAsync("/api/v1/admin/usage/ai?days=90"));
        Assert.Equal(["days", "timezone"], Fields(ai));
        Assert.Equal("""[{"day":"2026-12-31","entries":[{"route":"market-briefing","model":"gemini-4-hydrogen","calls":90,"fallbacks":0,"failures":1,"promptTokens":1200,"outputTokens":null}]}]""",
            ai.GetProperty("days").GetRawText());

        var access = await Read(await client.GetAsync("/api/v1/admin/access"));
        Assert.Equal(["admins", "allowed", "revision", "takesEffectSeconds", "tokenLifetimeSeconds", "updatedAt", "updatedBy"], Fields(access));
        Assert.Equal($$"""[{"email":"{{Admin}}","origin":"deploy"}]""", access.GetProperty("admins").GetRawText());
        Assert.Equal(2, access.GetProperty("allowed").GetArrayLength());
        var refused = await Read(await client.PutAsJsonAsync("/api/v1/admin/access", new { baseRevision = 0, allowed = new[] { "c@example.com" }, admins = Array.Empty<string>() }), HttpStatusCode.Conflict);
        Assert.Equal("access_from_deploy", refused.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnInvestorWhoIsNotAnAdministratorReachesNoneOfTheRoutes()
    {
        var host = Host();
        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/config")).StatusCode);
        using var client = Client(host, admin: false);
        foreach (var route in new[] { Config, Config + "/history", "/api/v1/admin/usage/brapi", "/api/v1/admin/usage/ai", "/api/v1/admin/access" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(route)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(client, 0, new Dictionary<string, object?> { ["brapi.batchSize"] = 10 })).StatusCode);
        Assert.Equal(0, _store.Stored.Revision);
    }
}
