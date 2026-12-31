using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Settings;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CompreiNoTopo.Infrastructure.Auth;

/// The document system/access. Each member throws FirestoreUnavailableException when the store does not answer.
internal interface IAccessListStore
{
    bool IsConfigured { get; }
    Task<StoredAccess> ReadAsync(CancellationToken ct);
    /// Null when the stored revision is not the one before it.
    Task<StoredAccess?> SaveAsync(StoredAccess next, CancellationToken ct);
}

/// The copy of the allowed ones in the database of the app, where the Firestore Rules read it. A rule cannot read another database.
/// Each member throws FirestoreUnavailableException when the copy does not answer.
internal interface IAccessCopy
{
    /// Takes out who is not in next, and adds nobody. After it an older revision is no longer accepted.
    Task WithdrawAsync(StoredAccess next, CancellationToken ct);
    /// Makes the copy equal to what is stored, unless it already has a newer revision.
    Task PublishAsync(StoredAccess stored, CancellationToken ct);
}

/// Keeps in OAuthPkceService what the platform added to the lists of the deploy, with the same photo of a minute as the settings.
/// The deploy never depends on this: without a document or a store, only its lists decide.
public sealed class AccessDirectory : IAccessDirectory
{
    private static readonly TimeSpan Keep = TimeSpan.FromSeconds(60);
    // A request waits this long for a renewal. The read goes on without it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(5);

    private readonly OAuthPkceService _oauth;
    // The services of authorization are built on the probe too. Only a request with a token needs these two.
    private readonly Lazy<IAccessListStore> _list;
    private readonly Lazy<ISettings> _settings;
    private readonly Lazy<IAccessCopy?> _copy;
    private readonly TimeProvider _clock;
    private readonly ILogger<AccessDirectory> _logger;
    private readonly Lock _turn = new();
    private DateTimeOffset _due = DateTimeOffset.MinValue;
    private Task _reading = Task.CompletedTask;
    private int _saves;
    // The revision this process knows to be in the copy.
    private int _copied;

    public AccessDirectory(OAuthPkceService oauth, IServiceProvider services, TimeProvider clock, ILogger<AccessDirectory> logger)
        : this(oauth, () => new FirestoreAccessListStore(services.GetRequiredService<FirestoreDbFactory>()),
            services.GetRequiredService<ISettings>, clock, logger, () => Copy(services))
    { }

    /// Only the API of production has a copy: another database must not write over the one the app uses.
    private static FirestoreAccessCopy? Copy(IServiceProvider services) =>
        services.GetRequiredService<FirestoreDbFactory>() is { ProjectId: FirestoreDbFactory.DefaultProjectId, DatabaseId: FirestoreDbFactory.DefaultDatabaseId }
            ? new(() => services.GetRequiredService<NamedAlertStore>().Db) : null;

    internal AccessDirectory(OAuthPkceService oauth, Func<IAccessListStore> store, Func<ISettings> settings, TimeProvider clock,
        ILogger<AccessDirectory> logger, Func<IAccessCopy?>? copy = null) =>
        (_oauth, _list, _settings, _clock, _logger, _copy) = (oauth, new(store), new(settings), clock, logger, new(copy ?? (() => null)));

    /// CONFIG_SOURCE=env is the way back when the platform has a wrong list.
    private bool Ignored => _settings.Value.Current.Source == SettingsSource.Env;

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (Ignored) return;
        var reading = Renew();
        if (reading.IsCompleted) return;
        await Task.WhenAny(reading, Task.Delay(Patience, ct));
        ct.ThrowIfCancellationRequested();
    }

    /// The read in flight, or a new one when the photo is due. The task never fails.
    private Task Renew()
    {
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
                    if (!_list.Value.IsConfigured) return;
                    using var limit = new CancellationTokenSource(ReadLimit);
                    var read = await _list.Value.ReadAsync(limit.Token);
                    Use(read, saves);
                    // No request waits for it.
                    _ = PublishAsync(read);
                }
                catch (Exception error)
                {
                    _logger.LogWarning("Listas de acesso da plataforma não lidas. Valem as últimas conhecidas. {Kind}", error.GetType().Name);
                }
            });
        }
    }

    /// Never fails: what is missing in the copy only keeps somebody out, and the next renewal tries again.
    /// This is also what makes the first copy of a list that existed before it.
    private async Task PublishAsync(StoredAccess stored)
    {
        if (stored.Revision == 0 || stored.Revision == Volatile.Read(ref _copied)) return;
        try
        {
            if (_copy.Value is not { } copy) return;
            using var limit = new CancellationTokenSource(ReadLimit);
            await copy.PublishAsync(stored, limit.Token);
            Volatile.Write(ref _copied, stored.Revision);
        }
        catch (Exception error)
        {
            _logger.LogWarning("Cópia das listas de acesso não gravada no banco do app. Nova tentativa na próxima leitura. {Kind}", error.GetType().Name);
        }
    }

    private void Use(StoredAccess read, int saves)
    {
        // A slow read does not undo what was saved after it began.
        lock (_turn) if (saves == _saves) _oauth.UsePlatform(read);
    }

    private async Task<StoredAccess> ReadStoredAsync(CancellationToken ct)
    {
        int saves;
        lock (_turn) saves = _saves;
        var stored = await _list.Value.ReadAsync(ct);
        Use(stored, saves);
        return stored;
    }

    public async Task<AccessListsResponse> ReadAsync(CancellationToken ct) =>
        Describe(Ignored ? StoredAccess.Empty : await ReadStoredAsync(ct));

    public async Task<AccessSaved> SaveAsync(int baseRevision, IReadOnlyList<string?> allowed, IReadOnlyList<string?> admins,
        string actor, CancellationToken ct)
    {
        if (Ignored)
            return new AccessSaved.Conflict(new("access_from_deploy", "CONFIG_SOURCE=env: valem só as listas do deploy nesta revisão do serviço.", null));
        var stored = await ReadStoredAsync(ct);
        // The request was authorized by a photo that may be a minute old.
        if (!_oauth.IsAdminEmail(actor, stored)) return new AccessSaved.Revoked();
        if (stored.Revision != baseRevision) return Outdated(stored.Revision);

        var errors = new List<SettingError>();
        var next = new StoredAccess(stored.Revision + 1, Accept("allowed", allowed, _oauth.IsDeployAllowed, errors),
            Accept("admins", admins, _oauth.IsDeployAdmin, errors), actor, _clock.GetUtcNow());
        if (errors.Count == 0)
        {
            if (!_oauth.IsEmailAllowed(actor, next)) errors.Add(new("allowed", "self_removal"));
            else if (!_oauth.IsAdminEmail(actor, next)) errors.Add(new("admins", "self_removal"));
            // One without access would become an administrator again as soon as somebody let them in.
            if (next.Admins.Any(e => !_oauth.IsEmailAllowed(e, next))) errors.Add(new("admins", "cross_check"));
        }
        if (errors.Count > 0) return new AccessSaved.Refused(errors);
        if (Same(stored.Allowed, next.Allowed) && Same(stored.Admins, next.Admins)) return new AccessSaved.Done(Describe(stored));

        // Who leaves goes out of the copy first. When that fails nothing changes, so nobody keeps an access the list no longer shows.
        if (stored.Allowed.Except(next.Allowed).Any() && _copy.Value is { } copy) await copy.WithdrawAsync(next, ct);
        if (await _list.Value.SaveAsync(next, ct) is not { } saved)
        {
            var current = await ReadStoredAsync(ct);
            await PublishAsync(current);
            return Outdated(current.Revision);
        }
        lock (_turn)
        {
            _saves++;
            _oauth.UsePlatform(saved);
        }
        await PublishAsync(saved);
        return new AccessSaved.Done(Describe(saved));
    }

    /// The ones of the deploy may come in the request, and are not copied: leaving the deploy takes them out.
    private static string[] Accept(string list, IReadOnlyList<string?> sent, Func<string, bool> deploy, List<SettingError> errors)
    {
        var emails = sent.Select(AccessEmail.Read).ToArray();
        if (emails.Contains(null))
        {
            errors.Add(new(list, "bad_format"));
            return [];
        }
        string[] own = [.. emails.OfType<string>().Where(e => !deploy(e)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (own.Length > AccessEmail.Limit) errors.Add(new(list, "too_many", 0, AccessEmail.Limit));
        return own;
    }

    private static bool Same(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.ToHashSet(StringComparer.Ordinal).SetEquals(b);

    private static AccessSaved.Conflict Outdated(int revision) =>
        new(new("revision_conflict", "As listas de acesso mudaram desde a leitura. Leia de novo e revise as alterações.", revision));

    private AccessListsResponse Describe(StoredAccess stored) => new(stored.Revision,
        Entries(_oauth.DeployAllowed, stored.Allowed, stored), Entries(_oauth.DeployAdmins, stored.Admins, stored), stored.UpdatedBy,
        stored.UpdatedAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), (int)Keep.TotalSeconds, OAuthPkceService.TokenSeconds);

    /// Only who really has access: being an administrator is worth nothing without it.
    private AccessEntry[] Entries(IEnumerable<string> deploy, IEnumerable<string> platform, StoredAccess stored)
    {
        string[] first = [.. deploy.Where(e => _oauth.IsEmailAllowed(e, stored)).Order(StringComparer.Ordinal)];
        return [.. first.Select(e => new AccessEntry(e, "deploy")), .. platform.Except(first).Where(e => _oauth.IsEmailAllowed(e, stored))
            .Order(StringComparer.Ordinal).Select(e => new AccessEntry(e, "platform"))];
    }
}
