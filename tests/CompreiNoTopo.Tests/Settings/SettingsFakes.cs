using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;

namespace CompreiNoTopo.Tests.Settings;

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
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
    /// Runs between the reading of the use case and the write, as another administrator would.
    public Action? BeforeSave;

    public bool IsConfigured { get; init; } = true;

    public async Task<StoredSettings> ReadAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        if (Gate is { } gate) await gate.Task.WaitAsync(ct);
        return Down ? throw new FirestoreUnavailableException("offline") : Stored;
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
