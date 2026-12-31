using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;

namespace CompreiNoTopo.Infrastructure.Settings;

/// The defaults of the catalog, for a service made outside the container.
internal sealed class DefaultSettings : ISettings
{
    public static readonly ISettings Instance = new DefaultSettings();

    public SettingsView Current { get; } = new(StoredSettings.Empty, SettingsSource.Env, _ => null);
    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;
    public Task<SettingsView> ReadAsync(CancellationToken ct) => Task.FromResult(Current);
    public SettingsView Preview(StoredSettings stored) => new(stored, SettingsSource.Env, _ => null);
    public void Accept(StoredSettings stored) { }
}
