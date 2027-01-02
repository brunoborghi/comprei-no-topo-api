using CompreiNoTopo.Infrastructure.Analytics;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Infrastructure;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CompreiNoTopo.Tests.Analytics;

public sealed class AnalyticsConsentTests
{
    private sealed class Clock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2027, 1, 5, 12, 0, 0, TimeSpan.Zero);
    }

    private readonly Clock _clock = new();

    private MemoryCache Cache() => new(new MemoryCacheOptions { SizeLimit = 16, Clock = _clock });

    [Fact]
    public async Task TheAnswerIsOfItsAccountAndIsKeptForTenMinutes()
    {
        using var cache = Cache();
        var (asked, enabled) = (new List<string>(), false);
        var consent = new AnalyticsConsent((account, _) =>
        {
            asked.Add(account);
            return Task.FromResult(account == "B" || enabled);
        }, cache, NullLogger<AnalyticsConsent>.Instance);

        Assert.False(await consent.AllowsAsync("A", default));
        Assert.True(await consent.AllowsAsync("B", default));
        enabled = true;
        _clock.UtcNow += TimeSpan.FromMinutes(9.9);
        Assert.False(await consent.AllowsAsync("A", default));
        Assert.Equal(["A", "B"], asked);
        _clock.UtcNow += TimeSpan.FromMinutes(0.2);
        Assert.True(await consent.AllowsAsync("A", default));
        Assert.Equal(["A", "B", "A"], asked);
    }

    [Fact]
    public async Task AFailureDoesNotAllowAndIsNotKept()
    {
        using var cache = Cache();
        var refused = new RefusedFirestore();
        var consent = new AnalyticsConsent(new NamedAlertStore(refused.Db), cache, NullLogger<AnalyticsConsent>.Instance);
        Assert.False(await consent.AllowsAsync("A", default));
        var once = refused.Asked;
        Assert.True(once > 0);
        Assert.False(await consent.AllowsAsync("A", default));
        Assert.True(refused.Asked > once);
    }

    [Fact]
    public async Task EventsThatGoOutTogetherReadTheProfileOnce()
    {
        using var cache = Cache();
        var (asked, answer) = (0, new TaskCompletionSource<bool>());
        var consent = new AnalyticsConsent((_, _) =>
        {
            Interlocked.Increment(ref asked);
            return answer.Task;
        }, cache, NullLogger<AnalyticsConsent>.Instance);
        var waiting = Enumerable.Range(0, 5).Select(_ => consent.AllowsAsync("A", default)).ToArray();
        answer.SetResult(true);
        Assert.All(await Task.WhenAll(waiting), Assert.True);
        Assert.Equal(1, asked);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Fundamentals")]
    [IntegrationFact("FIRESTORE_EMULATOR_HOST", "127.0.0.1:18631")]
    public async Task TheProfileOfTheAppSaysWhetherItIsOn()
    {
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-consent-" + Guid.NewGuid().ToString("N")[..8],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        await db.Document("users/absent").SetAsync(new { displayName = "synthetic" });
        await db.Document("users/on").SetAsync(new { analyticsEnabled = true });
        await db.Document("users/off").SetAsync(new { analyticsEnabled = false });
        await db.Document("users/strange").SetAsync(new { analyticsEnabled = "no" });
        using var cache = Cache();
        var consent = new AnalyticsConsent(new NamedAlertStore(db), cache, NullLogger<AnalyticsConsent>.Instance);
        foreach (var (account, allowed) in new[] { ("nobody", true), ("absent", true), ("on", true), ("off", false), ("strange", false) })
            Assert.Equal((account, allowed), (account, await consent.AllowsAsync(account, default)));
    }
}
