using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Settings;

namespace CompreiNoTopo.Tests.Settings;

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class SettingsChanges
{
    /// What another administrator saves, seen once the photo is due. A read already in flight took the document of before, and
    /// while it lasts no other one begins: it ends first. With the real clock a read never lasts as long as a photo.
    public static async Task ChangeAsync(this PlatformSettings settings, ManualClock clock, Action change)
    {
        await settings.Reading;
        change();
        clock.Now += PlatformSettings.Keep;
        await settings.RefreshAsync(default);
        // The refresh gives up after a second, which a busy machine may take.
        await settings.Reading;
    }
}

/// The document and its history in memory, with the same check of the revision as the real one.
internal sealed class MemorySettingsStore : ISettingsStore
{
    public StoredSettings Stored = StoredSettings.Empty;
    public List<SettingsRevision> History { get; } = [];
    public bool Down;
    public int Reads;
    /// When set, a read waits for it.
    public TaskCompletionSource? Gate;
    /// When set, a read that already took the document waits for it: what is saved meanwhile is not in it.
    public Func<Task>? Taken;
    /// Runs between the reading of the use case and the write, as another administrator would.
    public Action? BeforeSave;

    public bool IsConfigured { get; init; } = true;

    public async Task<StoredSettings> ReadAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        if (Gate is { } gate) await gate.Task.WaitAsync(ct);
        var stored = Stored;
        if (Taken is { } taken) await taken();
        return Down ? throw new FirestoreUnavailableException("offline") : stored;
    }

    public Task<StoredSettings?> SaveAsync(StoredSettings next, SettingsRevision revision, CancellationToken ct)
    {
        BeforeSave?.Invoke();
        if (Down) throw new FirestoreUnavailableException("offline");
        if (Stored.Revision != next.Revision - 1) return Task.FromResult<StoredSettings?>(null);
        Stored = next;
        History.Insert(0, revision);
        return Task.FromResult<StoredSettings?>(next);
    }

    public Task<IReadOnlyList<SettingsRevision>> HistoryAsync(int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SettingsRevision>>([.. History.Take(limit)]);

    public void Set(string key, object value) => Stored = Stored with
    {
        Revision = Stored.Revision + 1,
        Values = new Dictionary<string, object>(Stored.Values) { [key] = value }
    };
}
