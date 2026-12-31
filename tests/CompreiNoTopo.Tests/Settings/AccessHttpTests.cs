using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Auth;
using CompreiNoTopo.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

/// The document in memory, with the same check of the revision as the real one.
internal sealed class MemoryAccessStore : IAccessListStore
{
    public StoredAccess Stored = StoredAccess.Empty;
    public bool Down;
    public int Reads, Writes;
    public TaskCompletionSource? Gate;
    /// Runs between the reading of the directory and the write, as another administrator would.
    public Action? BeforeSave;

    public bool IsConfigured { get; init; } = true;

    public async Task<StoredAccess> ReadAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        var read = Stored;
        if (Gate is { } gate) await gate.Task.WaitAsync(ct);
        return Down ? throw new FirestoreUnavailableException("offline") : read;
    }

    public Task<StoredAccess?> SaveAsync(StoredAccess next, CancellationToken ct)
    {
        BeforeSave?.Invoke();
        if (Down) throw new FirestoreUnavailableException("offline");
        if (Stored.Revision != next.Revision - 1) return Task.FromResult<StoredAccess?>(null);
        Writes++;
        return Task.FromResult<StoredAccess?>(Stored = next);
    }

    public void Set(string[] allowed, params string[] admins) =>
        Stored = new(Stored.Revision + 1, allowed, admins, "a@example.com", new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
}

/// The copy in memory, with the same check of the revision as the real one.
internal sealed class MemoryAccessCopy : IAccessCopy
{
    public int Revision, Writes;
    public string[] Allowed = [];
    public bool Down;

    public Task WithdrawAsync(StoredAccess next, CancellationToken ct) => Write(next.Revision, [.. Allowed.Intersect(next.Allowed)]);
    public Task PublishAsync(StoredAccess stored, CancellationToken ct) => Write(stored.Revision, [.. stored.Allowed]);

    private Task Write(int revision, string[] allowed)
    {
        if (Down) throw new FirestoreUnavailableException("offline");
        if (Revision > revision) return Task.CompletedTask;
        Writes++;
        (Revision, Allowed) = (revision, allowed);
        return Task.CompletedTask;
    }
}

public sealed class AccessHttpTests : IDisposable
{
    private const string Access = "/api/v1/admin/access";
    // The first two are in the lists of the deploy. The others are not.
    private const string Admin = "a@example.com", Investor = "b@example.com", Guest = "c@example.com", Other = "d@example.com";
    private readonly MemoryAccessStore _store = new();
    private readonly MemoryAccessCopy _copy = new();
    private readonly ManualClock _clock = new();
    private readonly List<IDisposable> _open = [];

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
                services.AddSingleton<ISettingsStore>(new MemorySettingsStore());
                services.AddSingleton<IAccessDirectory>(sp => new AccessDirectory(sp.GetRequiredService<OAuthPkceService>(), () => _store,
                    sp.GetRequiredService<ISettings>, _clock, NullLogger<AccessDirectory>.Instance, () => _copy));
            });
        });
        _open.Add(host);
        _open.Add(root);
        return host;
    }

    private HttpClient Client(WebApplicationFactory<Program> host, string email, bool admin = false)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminDividendHttpTests.MintToken(email, admin));
        _open.Insert(0, client);
        return client;
    }

    public void Dispose() => _open.ForEach(o => o.Dispose());

    private static async Task<JsonElement> Read(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"{response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static Task<HttpResponseMessage> Put(HttpClient client, int? revision, string?[]? allowed, string?[]? admins) =>
        client.PutAsJsonAsync(Access, new { baseRevision = revision, allowed, admins });

    private static async Task<HttpStatusCode> Me(HttpClient client) => (await client.GetAsync("/api/v1/auth/me")).StatusCode;

    private static string[] Entries(JsonElement body, string list) => [.. body.GetProperty(list).EnumerateArray()
        .Select(e => e.GetProperty("email").GetString() + " " + e.GetProperty("origin").GetString())];

    private static async Task<string[]> Refused(HttpResponseMessage response) =>
        [.. (await Read(response, HttpStatusCode.UnprocessableEntity)).GetProperty("errors").EnumerateArray()
            .Select(e => e.GetProperty("key").GetString() + " " + e.GetProperty("code").GetString())];

    [Fact]
    public async Task AnEmailAddedToThePlatformEntersWithinSixtySecondsAndLeavesTheSameWay()
    {
        using var guest = Client(Host(), Guest);
        Assert.Equal(HttpStatusCode.Forbidden, await Me(guest));
        _store.Set([Guest]);
        _clock.Now += TimeSpan.FromSeconds(59);
        Assert.Equal(HttpStatusCode.Forbidden, await Me(guest));
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
        Assert.Equal(2, _store.Reads);

        _store.Set([]);
        _clock.Now += TimeSpan.FromSeconds(60);
        using var refused = await guest.GetAsync("/api/auth/me");
        Assert.Equal("ACCESS_REVOKED", (await Read(refused, HttpStatusCode.Forbidden)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task AnAdministratorOfThePlatformNeedsBothLists()
    {
        _store.Set([], Guest);
        using var guest = Client(Host(), Guest, admin: true);
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync(Access)).StatusCode);
        _store.Set([Guest]);
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync(Access)).StatusCode);
        _store.Set([Guest], Guest);
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.OK, (await guest.GetAsync(Access)).StatusCode);
        Assert.True((await Read(await guest.GetAsync("/api/v1/auth/me"))).GetProperty("isAdmin").GetBoolean());
        // Without the scope the list does not help.
        using var plain = Client(Host(), Guest);
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync(Access)).StatusCode);
    }

    [Fact]
    public async Task TheListsShowWhereEachEmailCameFromAndTheAnswerSaysWhenItTakesEffect()
    {
        var host = Host();
        using var admin = Client(host, Admin, admin: true);
        // The ones of the deploy may come back in the request. They are not copied to the platform.
        using var response = await Put(admin, 0, [Admin, " C@Example.com ", Guest], [Admin, Guest]);
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        var body = await Read(response);
        Assert.Equal(["admins", "allowed", "revision", "takesEffectSeconds", "tokenLifetimeSeconds", "updatedAt", "updatedBy"],
            body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, body.GetProperty("revision").GetInt32());
        Assert.Equal([Admin + " deploy", Investor + " deploy", Guest + " platform"], Entries(body, "allowed"));
        Assert.Equal([Admin + " deploy", Guest + " platform"], Entries(body, "admins"));
        Assert.Equal((60, 3600), (body.GetProperty("takesEffectSeconds").GetInt32(), body.GetProperty("tokenLifetimeSeconds").GetInt32()));
        Assert.Equal((Admin, "2026-12-31T12:00:00.0000000Z"), (body.GetProperty("updatedBy").GetString(), body.GetProperty("updatedAt").GetString()));
        Assert.Equal([Guest], _store.Stored.Allowed);
        Assert.Equal([Guest], _store.Stored.Admins);
        Assert.Equal(body.GetRawText(), (await Read(await admin.GetAsync(Access))).GetRawText());
        // This process uses it at once.
        using var guest = Client(host, Guest);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));

        // Nothing different, nothing recorded.
        await Read(await Put(admin, 1, [Guest], [Guest]));
        Assert.Equal(1, _store.Writes);
    }

    [Fact]
    public async Task ThePlatformNeverRemovesWhoIsInTheDeploy()
    {
        var host = Host();
        using var admin = Client(host, Admin, admin: true);
        var body = await Read(await Put(admin, 0, [Guest], []));
        body = await Read(await Put(admin, 1, [], []));
        Assert.Equal([Admin + " deploy", Investor + " deploy"], Entries(body, "allowed"));
        Assert.Equal([Admin + " deploy"], Entries(body, "admins"));
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(Access)).StatusCode);
        using var investor = Client(host, Investor);
        Assert.Equal(HttpStatusCode.OK, await Me(investor));
    }

    [Fact]
    public async Task AnAdministratorCannotRemoveTheirOwnAccess()
    {
        _store.Set([Guest, Other], Guest, Other);
        using var guest = Client(Host(), Guest, admin: true);
        Assert.Equal(["admins self_removal"], await Refused(await Put(guest, 1, [Guest, Other], [Other])));
        Assert.Contains("allowed self_removal", await Refused(await Put(guest, 1, [Other], [Guest, Other])));
        Assert.Contains("allowed self_removal", await Refused(await Put(guest, 1, [], [])));
        Assert.Equal((1, 0), (_store.Stored.Revision, _store.Writes));
        // Another one may be removed.
        await Read(await Put(guest, 1, [Guest], [Guest]));
        Assert.Equal([Guest], _store.Stored.Admins);
    }

    [Fact]
    public async Task ABadListIsRefusedWhole()
    {
        using var admin = Client(Host(), Admin, admin: true);
        foreach (var email in new[] { "", "c", "c@", "@example.com", "c@example", "c d@example.com", "c@example.com,d@example.com", "c@example.com\n;", "ç@example.com", new string('c', 250) + "@example.com", null })
            Assert.Equal(["allowed bad_format"], await Refused(await Put(admin, 0, [Guest, email], [])));
        Assert.Equal(["admins bad_format"], await Refused(await Put(admin, 0, [Guest], ["x"])));
        var many = Enumerable.Range(0, 51).Select(i => $"n{i}@example.com").ToArray();
        Assert.Equal(["allowed too_many"], await Refused(await Put(admin, 0, many, [])));
        // An administrator without access would be one in name only, until somebody let them in again.
        Assert.Equal(["admins cross_check"], await Refused(await Put(admin, 0, [], [Guest])));
        foreach (var (revision, allowed, admins) in new[] { ((int?)null, new[] { Guest }, Array.Empty<string>()), (0, null!, []), (0, [], null!) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Put(admin, revision, allowed, admins)).StatusCode);
        Assert.Equal((0, 0), (_store.Stored.Revision, _store.Writes));
        await Read(await Put(admin, 0, many[..50], []));
    }

    [Fact]
    public async Task AnOldRevisionIsRefusedBeforeAndDuringTheWrite()
    {
        using var admin = Client(Host(), Admin, admin: true);
        _store.Set([Guest]);
        var body = await Read(await Put(admin, 0, [Other], []), HttpStatusCode.Conflict);
        Assert.Equal(("revision_conflict", 1), (body.GetProperty("code").GetString(), body.GetProperty("revision").GetInt32()));
        _store.BeforeSave = () => { _store.BeforeSave = null; _store.Set([]); };
        body = await Read(await Put(admin, 1, [Other], []), HttpStatusCode.Conflict);
        Assert.Equal(("revision_conflict", 2), (body.GetProperty("code").GetString(), body.GetProperty("revision").GetInt32()));
        Assert.Empty(_store.Stored.Allowed);
    }

    /// The photo of this process may be a minute old. A write is decided over what is stored now.
    [Fact]
    public async Task WhoHasJustBeenRemovedCannotPutThemselvesBack()
    {
        _store.Set([Guest], Guest);
        using var guest = Client(Host(), Guest, admin: true);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
        _store.Set([]);
        var body = await Read(await Put(guest, 2, [Guest], [Guest]), HttpStatusCode.Forbidden);
        Assert.Equal("ACCESS_REVOKED", body.GetProperty("code").GetString());
        Assert.Equal(0, _store.Writes);
        Assert.Equal(HttpStatusCode.Forbidden, await Me(guest));
    }

    [Fact]
    public async Task WithoutADocumentOrWithoutTheStoreTheListsOfTheDeployDecide()
    {
        foreach (var down in new[] { false, true })
        {
            _store.Down = down;
            var host = Host();
            using var admin = Client(host, Admin, admin: true);
            using var investor = Client(host, Investor, admin: true);
            using var guest = Client(host, Guest, admin: true);
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Forbidden), (await Me(admin), await Me(investor), await Me(guest)));
            Assert.Equal(down ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, (await admin.GetAsync(Access)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await investor.GetAsync(Access)).StatusCode);
        }
        using var again = Client(Host(), Admin, admin: true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Put(again, 0, [Guest], [])).StatusCode);
    }

    [Fact]
    public async Task AFailedReadKeepsTheLastListsAndADeletedDocumentRemovesThem()
    {
        _store.Set([Guest]);
        using var guest = Client(Host(), Guest);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
        _store.Down = true;
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
        _store.Down = false;
        _store.Stored = StoredAccess.Empty;
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.Forbidden, await Me(guest));
    }

    [Fact]
    public async Task ASlowReadHoldsARequestForAMomentAndDoesNotUndoASave()
    {
        _store.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = Host();
        using var admin = Client(host, Admin, admin: true);
        Assert.Equal(HttpStatusCode.OK, await Me(admin).WaitAsync(TimeSpan.FromSeconds(20)));
        var slow = _store.Gate;
        _store.Gate = null;
        await Read(await Put(admin, 0, [Guest], []));
        slow.SetResult();
        await Task.Delay(100);
        using var guest = Client(host, Guest);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
    }

    [Fact]
    public async Task WithTheSourceInTheDeployThePlatformIsIgnored()
    {
        _store.Set([Guest], Guest);
        var host = Host("env");
        using var guest = Client(host, Guest);
        Assert.Equal(HttpStatusCode.Forbidden, await Me(guest));
        using var admin = Client(host, Admin, admin: true);
        Assert.Equal([Admin + " deploy"], Entries(await Read(await admin.GetAsync(Access)), "admins"));
        var body = await Read(await Put(admin, 1, [], []), HttpStatusCode.Conflict);
        Assert.Equal("access_from_deploy", body.GetProperty("code").GetString());
        Assert.Equal((0, 0), (_store.Reads, _store.Writes));
    }

    [Fact]
    public async Task TheCopyForTheRulesFollowsEachSaveAndNeverHasTheListsOfTheDeploy()
    {
        using var admin = Client(Host(), Admin, admin: true);
        await Read(await Put(admin, 0, [Admin, Guest, Other], []));
        Assert.Equal((1, 1), (_copy.Revision, _copy.Writes));
        Assert.Equal([Guest, Other], _copy.Allowed);
        await Read(await Put(admin, 1, [Other], []));
        Assert.Equal(2, _copy.Revision);
        Assert.Equal([Other], _copy.Allowed);
    }

    [Fact]
    public async Task ARemovalIsRefusedWhenTheCopyCannotLoseTheEmail()
    {
        var host = Host();
        using var admin = Client(host, Admin, admin: true);
        await Read(await Put(admin, 0, [Guest], []));
        _copy.Down = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Put(admin, 1, [], [])).StatusCode);
        Assert.Equal([Guest], _store.Stored.Allowed);
        // An addition is kept, and reaches the copy when it answers again.
        await Read(await Put(admin, 1, [Guest, Other], []));
        Assert.Equal([Guest], _copy.Allowed);
        _copy.Down = false;
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.OK, await Me(admin));
        await Copied(2);
        Assert.Equal([Guest, Other], _copy.Allowed);
    }

    [Fact]
    public async Task ARemovalThatFailsOrLosesTheRaceNeverLeavesExtraAccessInTheCopy()
    {
        using var admin = Client(Host(), Admin, admin: true);
        await Read(await Put(admin, 0, [Guest, Other], []));
        // Another administrator saves in between. The copy ends equal to what is stored.
        _store.BeforeSave = () => { _store.BeforeSave = null; _store.Set([Guest]); };
        await Read(await Put(admin, 1, [Other], []), HttpStatusCode.Conflict);
        Assert.Equal(2, _copy.Revision);
        Assert.Equal([Guest], _copy.Allowed);
        // The list fails after the copy has lost the email: out of the copy, still in the list, until it is saved again.
        _store.BeforeSave = () => _store.Down = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Put(admin, 2, [], [])).StatusCode);
        Assert.Empty(_copy.Allowed);
        (_store.BeforeSave, _store.Down) = (null, false);
        await Read(await Put(admin, 2, [], []));
        Assert.Empty(_store.Stored.Allowed);
    }

    /// The list of before the copy existed gets there by itself, with one write per process.
    [Fact]
    public async Task AListThatAlreadyExistedIsCopiedOnceByTheFirstReading()
    {
        _store.Set([Guest]);
        using var guest = Client(Host(), Guest);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
        await Copied(1);
        Assert.Equal([Guest], _copy.Allowed);
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.Equal(HttpStatusCode.OK, await Me(guest));
        await Task.Delay(100);
        Assert.Equal((2, 1), (_store.Reads, _copy.Writes));
    }

    [Fact]
    public async Task WithoutAListOrWithTheSourceInTheDeployNothingIsCopied()
    {
        using var admin = Client(Host(), Admin);
        Assert.Equal(HttpStatusCode.OK, await Me(admin));
        _store.Set([Guest]);
        using var other = Client(Host("env"), Admin);
        Assert.Equal(HttpStatusCode.OK, await Me(other));
        await Task.Delay(100);
        Assert.Equal(0, _copy.Writes);
    }

    private async Task Copied(int revision)
    {
        for (var i = 0; i < 100 && _copy.Revision != revision; i++) await Task.Delay(50);
        Assert.Equal(revision, _copy.Revision);
    }

    private sealed class Codes : ICodeStore
    {
        private readonly Dictionary<string, PendingAuthCode> _kept = [];
        public Task SaveAsync(string code, PendingAuthCode entry, CancellationToken ct)
        {
            _kept[code] = entry;
            return Task.CompletedTask;
        }
        public Task<PendingAuthCode?> ConsumeAsync(string code, CancellationToken ct) =>
            Task.FromResult(_kept.Remove(code, out var entry) ? entry : null);
    }

    /// The exchange is a public route: nothing before it renews the lists.
    [Fact]
    public async Task ACodeIsExchangedOnlyByWhoStillHasAccess()
    {
        var root = Host();
        using var scope = root.Services.CreateScope();
        var (oauth, access) = (scope.ServiceProvider.GetRequiredService<OAuthPkceService>(), scope.ServiceProvider.GetRequiredService<IAccessDirectory>());
        var codes = new AuthorizationCodes(oauth, new Codes(), access);
        const string client = "comprei-no-topo-flutter", redirect = "compreinotopo://auth/callback";
        var verifier = new string('v', 64);
        var challenge = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(verifier)));
        Task<string> Issue(string scopes) => codes.IssueAsync(client, redirect, challenge, scopes, Guest, Guest, "Demo", 1, default);
        _store.Set([Guest], Guest);
        await access.RefreshAsync(default);
        var (kept, lost) = (await Issue("portfolio:read admin:write"), await Issue("portfolio:read admin:write"));
        Assert.True((await codes.ExchangeAsync(kept, client, redirect, verifier, default)).Success);
        _store.Set([Guest]);
        _clock.Now += TimeSpan.FromSeconds(60);
        Assert.False((await codes.ExchangeAsync(lost, client, redirect, verifier, default)).Success);
    }

    [Fact]
    public async Task PublicRoutesDoNotReadTheLists()
    {
        using var anonymous = Host().CreateClient();
        await anonymous.GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.Unauthorized, await Me(anonymous));
        Assert.Equal(0, _store.Reads);
    }
}
