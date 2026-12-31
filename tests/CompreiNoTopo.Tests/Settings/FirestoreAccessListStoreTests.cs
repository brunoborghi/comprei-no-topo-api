using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Infrastructure;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class FirestoreAccessListStoreTests
{
    [Fact]
    public void ADocumentInAnotherFormGivesAccessToNobody()
    {
        Assert.Same(StoredAccess.Empty, FirestoreAccessListStore.Parse(null));
        var odd = FirestoreAccessListStore.Parse(new Dictionary<string, object>
        {
            ["revision"] = "x",
            ["allowed"] = "c@example.com",
            ["admins"] = new List<object> { 1L, "*", " C@Example.com ", "c@example.com" }
        });
        Assert.Equal(0, odd.Revision);
        Assert.Empty(odd.Allowed);
        Assert.Equal(["c@example.com"], odd.Admins);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealDocumentKeepsOneWriter()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-access-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var store = new FirestoreAccessListStore(new FirestoreDbFactory(db));
        Assert.Equal(0, (await store.ReadAsync(default)).Revision);
        var at = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var first = new StoredAccess(1, ["c@example.com"], ["c@example.com"], "a@example.com", at);
        var results = await Task.WhenAll(store.SaveAsync(first, default), store.SaveAsync(first, default));
        Assert.Single(results, r => r is not null);
        var read = await store.ReadAsync(default);
        Assert.Equal((1, "a@example.com", at), (read.Revision, read.UpdatedBy, read.UpdatedAt));
        Assert.Equal(["c@example.com"], read.Allowed);
        Assert.Equal(["c@example.com"], read.Admins);
        Assert.NotNull(await store.SaveAsync(first with { Revision = 2, Allowed = [], Admins = [] }, default));
        Assert.Empty((await store.ReadAsync(default)).Allowed);
    }
}
