using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;

namespace CompreiNoTopo.Application.Abstractions;

/// The settings in force, from memory. Reading never waits and never throws for the store.
/// A photo older than a minute is renewed behind the read. Before each request the host waits for that, for a moment.
public interface ISettings
{
    SettingsView Current { get; }
    /// The same photo, without renewing it. For what also runs in the public routes, which never read the store.
    /// Whoever renews on reading has its own. The others have only one photo.
    SettingsView Known => Current;

    int Int(string key) => Current.Int(key);
    bool Bool(string key) => Current.Bool(key);
    decimal Decimal(string key) => Current.Decimal(key);
    TimeSpan Seconds(string key) => TimeSpan.FromSeconds(Current.Int(key));
    string Text(string key) => Current.Text(key);
    IReadOnlyList<string> List(string key) => Current.List(key);
    /// With where the value came from.
    SettingValue Find(string key) => Current.Find(key);

    /// Renews the photo when it is due. Requests at the same time share one read. A failure keeps the photo.
    Task RefreshAsync(CancellationToken ct);
    /// Reads now and answers with what is stored. Throws when it cannot be read.
    Task<SettingsView> ReadAsync(CancellationToken ct);
    /// What the document would be in force, without storing it.
    SettingsView Preview(StoredSettings stored);
    /// Uses in this process what has just been saved.
    void Accept(StoredSettings stored);
}

/// The document system/config and its history. Each member throws FirestoreUnavailableException when the store does not answer.
public interface ISettingsStore
{
    bool IsConfigured { get; }
    Task<StoredSettings> ReadAsync(CancellationToken ct);
    /// Stores the document and its revision in one write. Null when the stored revision is not the one before it.
    Task<StoredSettings?> SaveAsync(StoredSettings next, SettingsRevision revision, CancellationToken ct);
    /// The most recent first.
    Task<IReadOnlyList<SettingsRevision>> HistoryAsync(int limit, CancellationToken ct);
}

public interface IMarketSessions
{
    /// Null while the API does not calculate the state of the markets.
    MarketSessionsView? Read();
}

public interface IAiUsageReader
{
    /// Adds to the day of today. The entry has only the route, the model and numbers: no text sent to the model or received from it.
    Task RecordAsync(IReadOnlyList<AiUsageEntry> entries, CancellationToken ct);
    /// The days that have a count, in order of date.
    Task<IReadOnlyList<AiUsageDay>> ReadAsync(int days, CancellationToken ct);
}

/// The lists of the deploy plus the ones of the platform.
public interface IAccessDirectory
{
    /// Renews the lists in force when they are due, waiting a moment. A failure keeps the last ones known.
    Task RefreshAsync(CancellationToken ct);
    /// Reads now and answers with what is stored. Throws when it cannot be read.
    Task<AccessListsResponse> ReadAsync(CancellationToken ct);
    /// Replaces both lists of the platform, or nothing. The actor is who asks, and has to go on being an administrator.
    Task<AccessSaved> SaveAsync(int baseRevision, IReadOnlyList<string?> allowed, IReadOnlyList<string?> admins, string actor, CancellationToken ct);
}
