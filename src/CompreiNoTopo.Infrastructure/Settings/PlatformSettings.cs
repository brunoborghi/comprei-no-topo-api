using System.Collections.Concurrent;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Settings;

/// Holds the photo of the settings of this process.
public sealed class PlatformSettings : ISettings
{
    internal static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);
    // A request waits this long for a renewal. The read goes on without it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(5);

    private readonly ISettingsStore _store;
    private readonly Func<string, string?> _env;
    private readonly TimeProvider _clock;
    private readonly ILogger<PlatformSettings> _logger;
    private readonly SettingsSource _source;
    private readonly ConcurrentDictionary<string, bool> _said = new(StringComparer.Ordinal);
    private readonly Lock _turn = new();
    private volatile SettingsView _view;
    private DateTimeOffset _due = DateTimeOffset.MinValue;
    private Task _reading = Task.CompletedTask;
    private int _saves;

    public PlatformSettings(ISettingsStore store, IConfiguration config, TimeProvider clock, ILogger<PlatformSettings> logger)
        : this(store, name => Environment.GetEnvironmentVariable(name) ?? config[name], clock, logger) { }

    internal PlatformSettings(ISettingsStore store, Func<string, string?> env, TimeProvider clock, ILogger<PlatformSettings> logger)
    {
        (_store, _env, _clock, _logger) = (store, env, clock, logger);
        _source = string.Equals(env("CONFIG_SOURCE")?.Trim(), "env", StringComparison.OrdinalIgnoreCase) ? SettingsSource.Env : SettingsSource.Platform;
        _view = Build(StoredSettings.Empty);
    }

    public SettingsView Known => _view;

    /// The read in flight, or the last one. It never fails. For the tests, which move the clock faster than a read ends.
    internal Task Reading { get { lock (_turn) return _reading; } }

    public SettingsView Current
    {
        get
        {
            _ = Renew();
            return _view;
        }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        var reading = Renew();
        if (reading.IsCompleted) return;
        await Task.WhenAny(reading, Task.Delay(Patience, ct));
        ct.ThrowIfCancellationRequested();
    }

    /// The read in flight, or a new one when the photo is due. The task never fails.
    private Task Renew()
    {
        if (_source == SettingsSource.Env) return Task.CompletedTask;
        lock (_turn)
        {
            if (!_reading.IsCompleted || _clock.GetUtcNow() < _due) return _reading;
            // Counted from here also when it fails, so that a store that is down is asked once a minute.
            _due = _clock.GetUtcNow() + Keep;
            var saves = _saves;
            return _reading = Task.Run(async () =>
            {
                try
                {
                    // Building the client may look for credentials on the network. It stays out of the thread of the request.
                    if (!_store.IsConfigured) return;
                    using var limit = new CancellationTokenSource(ReadLimit);
                    Use(await _store.ReadAsync(limit.Token), saves);
                }
                catch (Exception error)
                {
                    _logger.LogWarning("Configuração da plataforma não lida. Vale a última conhecida. {Kind}", error.GetType().Name);
                }
            });
        }
    }

    public async Task<SettingsView> ReadAsync(CancellationToken ct)
    {
        if (_source == SettingsSource.Env) return _view;
        int saves;
        lock (_turn) saves = _saves;
        var view = Build(await _store.ReadAsync(ct));
        Use(view.Stored, saves);
        return view;
    }

    public SettingsView Preview(StoredSettings stored) => new(stored, _source, _env);

    public void Accept(StoredSettings stored)
    {
        lock (_turn)
        {
            _saves++;
            _view = Build(stored);
        }
    }

    private void Use(StoredSettings read, int saves)
    {
        // A slow read does not undo what was saved after it began.
        lock (_turn) if (saves == _saves) _view = Build(read);
    }

    private SettingsView Build(StoredSettings stored)
    {
        var view = Preview(stored);
        foreach (var refused in view.Refused.Where(r => _said.TryAdd(r, true)))
            _logger.LogWarning("Valor de configuração recusado. Vale o padrão. {Setting}", refused);
        foreach (var ignored in view.Ignored.Where(i => _said.TryAdd(i, true)))
            _logger.LogWarning("Fonte desconhecida ignorada. Vale o resto da lista. Nomes aceitos em {Setting}", ignored);
        return view;
    }
}
