using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace CompreiNoTopo.Tests.Settings;

/// The real settings over a document in memory, for services built without the host.
internal sealed class LiveSettings
{
    /// What the code has when neither the platform nor the deploy says anything.
    public static ISettings Defaults => new LiveSettings().Settings;

    private readonly MemorySettingsStore _store = new();
    public ISettings Settings { get; }

    public LiveSettings() => Settings = new PlatformSettings(_store, _ => null, new ManualClock(), NullLogger<PlatformSettings>.Instance);

    /// As the administrator saves it. The value has the plain form of the document.
    public void Set(string key, object value)
    {
        _store.Set(key, value);
        Settings.Accept(_store.Stored);
    }
}
