namespace CompreiNoTopo.Application.Settings;

public enum SettingsSource { Platform, Env }

public sealed record SettingStamp(string? UpdatedBy, DateTimeOffset UpdatedAt);

/// The document as it is stored. Values has only the changed keys, in the plain form, and may have keys this version does not know.
public sealed record StoredSettings(int Revision, IReadOnlyDictionary<string, object> Values, IReadOnlyDictionary<string, SettingStamp> Stamps)
{
    public static readonly StoredSettings Empty = new(0, new Dictionary<string, object>(), new Dictionary<string, SettingStamp>());
}

/// Null means that the platform had, or has, no value for the key.
public sealed record SettingChange(string Key, object? Before, object? After);

public sealed record SettingsRevision(int Revision, string? UpdatedBy, DateTimeOffset? UpdatedAt, IReadOnlyList<SettingChange> Changes);

public sealed record SettingValue(SettingDefinition Definition, object Value, SettingOrigin Origin);

/// Every key with the value in force. It never changes: a new reading makes another one.
public sealed class SettingsView
{
    private readonly Dictionary<string, SettingValue> _values = new(StringComparer.Ordinal);

    public StoredSettings Stored { get; }
    public SettingsSource Source { get; }
    /// Each value that was refused, as the key and where it came from. Never the value.
    public IReadOnlyList<string> Refused { get; }
    /// Each list that lost a name nobody knows, in the same form, with the names that are accepted. The rest of the list is in force.
    public IReadOnlyList<string> Ignored { get; }
    public IReadOnlyCollection<SettingValue> All => _values.Values;

    /// By key: the platform, then the variable of the deploy, then the default. A refused value goes straight to the default.
    public SettingsView(StoredSettings stored, SettingsSource source, Func<string, string?> env)
    {
        (Stored, Source) = (stored, source);
        var refused = new List<string>();
        var ignored = new List<string>();
        object Known(SettingDefinition setting, object raw, string from)
        {
            var known = setting.Known(raw, out var lost);
            if (lost) ignored.Add($"{setting.Key} ({from}): {string.Join(", ", setting.Choices!)}");
            return known;
        }
        foreach (var setting in SettingsCatalog.All)
        {
            var (value, origin) = (setting.Default, SettingOrigin.Default);
            if (source == SettingsSource.Platform && stored.Values.TryGetValue(setting.Key, out var raw))
            {
                if (setting.Check(Known(setting, raw, "platform"), out var accepted) is null) (value, origin) = (accepted, SettingOrigin.Platform);
                else refused.Add(setting.Key + " (platform)");
            }
            else if (setting.Env is { } name && env(name) is { } text && !string.IsNullOrWhiteSpace(text))
            {
                var read = setting.FromEnvironment(text);
                if (read is not null && setting.Check(Known(setting, read, "env"), out var accepted) is null) (value, origin) = (accepted, SettingOrigin.Env);
                else
                {
                    refused.Add(setting.Key + " (env)");
                    if (read is null && setting.Unreadable is { } safe) (value, origin) = (safe, SettingOrigin.Env);
                }
            }
            _values[setting.Key] = new(setting, value, origin);
        }
        (Refused, Ignored) = (refused, ignored);
    }

    public SettingValue Find(string key) => _values.TryGetValue(key, out var value) ? value
        : throw new ArgumentException("Chave fora do catálogo: " + key, nameof(key));

    public int Int(string key) => Typed<int>(key);
    public bool Bool(string key) => Typed<bool>(key);
    public decimal Decimal(string key) => Typed<decimal>(key);
    public string Text(string key) => Typed<string>(key);
    public IReadOnlyList<string> List(string key) => Typed<IReadOnlyList<string>>(key);

    private T Typed<T>(string key) => Find(key).Value is T value ? value
        : throw new ArgumentException("Tipo diferente do catálogo: " + key, nameof(key));
}
