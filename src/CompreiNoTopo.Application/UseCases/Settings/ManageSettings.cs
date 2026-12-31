using System.Globalization;
using System.Text.Json;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;

namespace CompreiNoTopo.Application.UseCases.Settings;

public abstract record SettingsSaved
{
    public sealed record Done(AdminSettingsResponse Settings) : SettingsSaved;
    public sealed record Conflict(SettingsConflictResponse Reason) : SettingsSaved;
    public sealed record Refused(IReadOnlyList<SettingError> Errors) : SettingsSaved;
}

public sealed class ManageSettings(ISettings settings, ISettingsStore store, IMarketSessions sessions, TimeProvider clock)
{
    public async Task<ClientSettingsResponse> ForAppAsync(CancellationToken ct)
    {
        await settings.RefreshAsync(ct);
        var view = settings.Current;
        return new(view.Stored.Revision, view.All.Where(v => v.Definition.Client).ToDictionary(v => v.Definition.Key, v => v.Value),
            sessions.Read(), Text(clock.GetUtcNow()));
    }

    public async Task<AdminSettingsResponse> ReadAsync(CancellationToken ct) => Describe(await settings.ReadAsync(ct));

    public async Task<SettingsHistoryResponse> HistoryAsync(int limit, CancellationToken ct) =>
        new([.. (await store.HistoryAsync(limit, ct)).Select(r => new SettingsRevisionItem(r.Revision, r.UpdatedBy,
            r.UpdatedAt is { } at ? Text(at) : null, [.. r.Changes.Select(c => new SettingChangeItem(c.Key, c.Before, c.After))]))]);

    /// All of the changes or none of them.
    public async Task<SettingsSaved> SaveAsync(int baseRevision, IReadOnlyDictionary<string, JsonElement> changes, string? actor, CancellationToken ct)
    {
        if (settings.Current.Source == SettingsSource.Env)
            return new SettingsSaved.Conflict(new("config_from_deploy", "CONFIG_SOURCE=env: a plataforma está ignorada nesta revisão do serviço.", null));
        var view = await settings.ReadAsync(ct);
        var stored = view.Stored;
        if (stored.Revision != baseRevision) return Outdated(stored.Revision);

        var values = new Dictionary<string, object>(stored.Values, StringComparer.Ordinal);
        var stamps = new Dictionary<string, SettingStamp>(stored.Stamps, StringComparer.Ordinal);
        var errors = new List<SettingError>();
        var history = new List<SettingChange>();
        var now = clock.GetUtcNow();
        foreach (var (key, json) in changes)
        {
            if (SettingsCatalog.Find(key) is not { } setting)
            {
                errors.Add(new(key, "unknown_key"));
                continue;
            }
            var before = values.GetValueOrDefault(key);
            object? after = null;
            if (json.ValueKind != JsonValueKind.Null)
            {
                if (setting.Check(SettingsCatalog.Raw(json), out var accepted) is { } error)
                {
                    errors.Add(error);
                    continue;
                }
                after = accepted is int number ? (decimal)number : accepted;
            }
            if (Same(before, after)) continue;
            history.Add(new(key, before, after));
            if (after is null)
            {
                values.Remove(key);
                stamps.Remove(key);
            }
            else
            {
                values[key] = after;
                stamps[key] = new(actor, now);
            }
        }
        var next = new StoredSettings(stored.Revision + 1, values, stamps);
        if (errors.Count == 0) errors.AddRange(SettingsCatalog.CrossCheck(settings.Preview(next), [.. changes.Keys]));
        if (errors.Count > 0) return new SettingsSaved.Refused(errors);
        if (history.Count == 0) return new SettingsSaved.Done(Describe(view));

        if (await store.SaveAsync(next, new(next.Revision, actor, now, history), ct) is not { } saved)
            return Outdated((await settings.ReadAsync(ct)).Stored.Revision);
        settings.Accept(saved);
        return new SettingsSaved.Done(Describe(settings.Preview(saved)));
    }

    private static SettingsSaved.Conflict Outdated(int revision) =>
        new(new("revision_conflict", "A configuração mudou desde a leitura. Leia de novo e revise as alterações.", revision));

    private static bool Same(object? a, object? b) => a is IEnumerable<object> x && b is IEnumerable<object> y ? x.SequenceEqual(y) : Equals(a, b);

    private static AdminSettingsResponse Describe(SettingsView view) => new(view.Stored.Revision, Name(view.Source), [.. view.All.Select(v =>
    {
        var setting = v.Definition;
        var stamp = v.Origin == SettingOrigin.Platform ? view.Stored.Stamps.GetValueOrDefault(setting.Key) : null;
        return new SettingItem(setting.Key, setting.Group, Name(setting.Type), v.Value, setting.Default, setting.ZeroAllowed ? 0 : setting.Min, setting.Max,
            setting.Choices, Name(v.Origin), setting.Client ? "client" : "server", stamp?.UpdatedBy, stamp is null ? null : Text(stamp.UpdatedAt));
    })]);

    private static string Name<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static string Text(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}
