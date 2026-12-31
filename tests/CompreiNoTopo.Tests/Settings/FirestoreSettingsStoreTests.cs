using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Infrastructure;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Settings;

public sealed class FirestoreSettingsStoreTests
{
    [Fact]
    public void TheOldMaintenanceFieldIsReadUntilTheKeyHasAValue()
    {
        var old = new Dictionary<string, object> { ["schemaVersion"] = "1.3.0", ["maintenanceMode"] = true };
        Assert.Equal((0, (object)true), (FirestoreSettingsStore.Parse(old).Revision, FirestoreSettingsStore.Parse(old).Values["flags.maintenance"]));
        old["values"] = new Dictionary<string, object> { ["flags.maintenance"] = false, ["brapi.batchSize"] = 10L };
        Assert.Equal(false, FirestoreSettingsStore.Parse(old).Values["flags.maintenance"]);
        Assert.Equal(10m, FirestoreSettingsStore.Parse(old).Values["brapi.batchSize"]);
        Assert.Empty(FirestoreSettingsStore.Parse(null).Values);
    }

    private static SettingsRevision Revision(int number, object? before = null, object? after = null) =>
        new(number, "a@example.com", new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero), [new("brapi.batchSize", before, after)]);

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task TheRealDocumentKeepsOneWriterTheHistoryAndTheLastTwoHundred()
    {
        Assert.StartsWith("127.0.0.1:", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-settings-" + Guid.NewGuid().ToString("N")[..10],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var store = new FirestoreSettingsStore(new FirestoreDbFactory(db));
        Assert.Equal(0, (await store.ReadAsync(default)).Revision);
        var document = db.Collection("system").Document("config");
        await document.SetAsync(new Dictionary<string, object> { ["maintenanceMode"] = true, ["schemaVersion"] = "1.3.0" });

        var at = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        var values = new Dictionary<string, object>
        {
            ["brapi.batchSize"] = 10m,
            ["finance.cdiFallbackPct"] = 11.25m,
            ["lists.defaultStrip"] = new[] { "PETR4", "VALE3" }
        };
        var first = new StoredSettings(1, values, new Dictionary<string, SettingStamp> { ["brapi.batchSize"] = new("a@example.com", at) });
        // Two administrators from the same revision: one of them is told.
        var results = await Task.WhenAll(store.SaveAsync(first, Revision(1, null, 10m), default), store.SaveAsync(first, Revision(1, null, 10m), default));
        Assert.Single(results, r => r is not null);
        var read = await store.ReadAsync(default);
        Assert.Equal((1, (object)10m, (object)11.25m), (read.Revision, read.Values["brapi.batchSize"], read.Values["finance.cdiFallbackPct"]));
        Assert.Equal(["PETR4", "VALE3"], (IReadOnlyList<object>)read.Values["lists.defaultStrip"]);
        Assert.Equal(new SettingStamp("a@example.com", at), read.Stamps["brapi.batchSize"]);
        // The first save without the key turned the old field off for good.
        Assert.False(read.Values.ContainsKey("flags.maintenance"));
        Assert.False((await document.GetSnapshotAsync()).ContainsField("maintenanceMode"));

        // The history is cut in the same write.
        var history = document.Collection("revisions");
        var batch = db.StartBatch();
        for (var i = 2; i <= 200; i++) batch.Set(history.Document(i.ToString()), new Dictionary<string, object> { ["revision"] = i });
        batch.Update(document, "revision", 200);
        await batch.CommitAsync();
        Assert.NotNull(await store.SaveAsync(first with { Revision = 201, Values = new Dictionary<string, object>() }, Revision(201, 10m), default));
        Assert.Equal(200, (await history.GetSnapshotAsync()).Count);
        Assert.False((await history.Document("1").GetSnapshotAsync()).Exists);
        var last = Assert.Single(await store.HistoryAsync(1, default));
        Assert.Equal((201, "a@example.com", at), (last.Revision, last.UpdatedBy, last.UpdatedAt));
        Assert.Equal(new SettingChange("brapi.batchSize", 10m, null), Assert.Single(last.Changes));
        Assert.Empty((await store.ReadAsync(default)).Values);
    }
}
