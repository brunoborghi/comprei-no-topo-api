using System.Globalization;
using CompreiNoTopo.Domain.Services;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// An alert as it was read. ArmedAt is the last time the owner wrote it. Version tells whether it changed since.
internal sealed record ActiveAlert(string Owner, string Id, string Ticker, string Rule, double Target, DateTimeOffset CreatedAt, DateTimeOffset ArmedAt,
    DateTimeOffset? LastFiredAt, DocumentReference Reference, Timestamp Version);

/// Price and TradedAt are null when the alert is not of price.
internal sealed record AlertNotice(string Id, string Title, string Body, double? Price, DateTimeOffset? TradedAt);

internal sealed record PushDevice(string Token, DocumentReference Reference, Timestamp Version);

/// The alerts, notices and devices, in the database of the app. It opens no connection until Db is read.
public sealed class NamedAlertStore
{
    private const int Page = 500, MaxAlerts = 5000, MaxNotices = 200, MaxDevices = 20, MaxReceipts = 60, MaxTrim = 400;
    // The rules take ids of up to 128 characters, and an id of the app may have them all. The dot is of no id of the app.
    private const int LongId = 90;
    private const string LimitReceipt = "alerts.limit", LimitNotice = "alerts_limit";

    private readonly Lazy<FirestoreDb> _db;

    public NamedAlertStore() => _db = new(() => new FirestoreDbBuilder
    {
        ProjectId = "manifest-camera-vlhpf",
        DatabaseId = "ai-studio-compreinotopo-d38a7977-39d6-49f9-a2bb-429b57ab36c8"
    }.Build());

    internal NamedAlertStore(FirestoreDb emulator) => _db = new(() => emulator);

    internal FirestoreDb Db => _db.Value;

    internal static string NoticeId(ActiveAlert alert, string suffix) =>
        (alert.Id.Length > LongId ? Application.Abstractions.JobLease.Digest(alert.Id)[..40] : alert.Id) + "_" + suffix;

    /// Every active alert, in pages. It needs the index of the field "active" with the scope of the group.
    internal async Task<IReadOnlyList<ActiveAlert>> ActiveAsync(CancellationToken ct)
    {
        var alerts = new List<ActiveAlert>();
        var query = Db.CollectionGroup("priceAlerts").WhereEqualTo("active", true).OrderBy(FieldPath.DocumentId).Limit(Page);
        for (var (read, last) = (0, (DocumentSnapshot?)null); ;)
        {
            var page = await (last is null ? query : query.StartAfter(last)).GetSnapshotAsync(ct);
            alerts.AddRange(page.Documents.Select(Map).OfType<ActiveAlert>());
            if (page.Count < Page) return alerts;
            // Part of them would leave owners out without anybody knowing.
            if ((read += page.Count) >= MaxAlerts) throw new InvalidDataException("Limite de alertas ativos excedido.");
            last = page.Documents[^1];
        }
    }

    /// Null when it is not under its owner, or says nothing that can be evaluated.
    private static ActiveAlert? Map(DocumentSnapshot doc)
    {
        if (doc.Reference.Parent.Parent is not { Parent: { Id: "users", Parent: null } } user) return null;
        var data = doc.ToDictionary();
        DateTimeOffset? Instant(string key) => data.GetValueOrDefault(key) is Timestamp at ? at.ToDateTimeOffset() : null;
        if (data.GetValueOrDefault("ownerId") as string != user.Id || data.GetValueOrDefault("ruleType") is not string rule ||
            data.GetValueOrDefault("ticker") is not string ticker || string.IsNullOrWhiteSpace(ticker) || Instant("createdAt") is not { } created ||
            data.GetValueOrDefault("targetValue") is not (double or long)) return null;
        return new(user.Id, doc.Id, ticker, rule, Convert.ToDouble(data["targetValue"], CultureInfo.InvariantCulture), created, Instant("updatedAt") ?? created,
            Instant("lastFiredAt"), doc.Reference, doc.UpdateTime!.Value);
    }

    private static DocumentReference Receipt(DocumentReference user, string id) => user.Collection("alertReceipts").Document(id);

    /// The events already told of each alert. Only the server reads them: the notice cannot tell, because its owner may delete it.
    internal async Task<IReadOnlyDictionary<ActiveAlert, IReadOnlyList<string>>> ReceiptsAsync(IReadOnlyList<ActiveAlert> alerts, CancellationToken ct)
    {
        var told = new Dictionary<ActiveAlert, IReadOnlyList<string>>();
        foreach (var part in alerts.Chunk(100))
        {
            var found = (await Db.GetAllSnapshotsAsync(part.Select(a => Receipt(a.Reference.Parent.Parent, a.Id)), ct)).ToDictionary(s => s.Reference.Path);
            foreach (var alert in part)
                told[alert] = found[Receipt(alert.Reference.Parent.Parent, alert.Id).Path].TryGetValue<List<string>>("events", out var events) ? events : [];
        }
        return told;
    }

    /// The notices and the alert in one transaction. False when the alert is no longer the one that was read: it waits for the next run.
    /// Told is every event the alert has told, these included, or null when it is not of income.
    internal Task<bool> FireAsync(ActiveAlert alert, IReadOnlyList<AlertNotice> notices, double value, bool rests, IReadOnlyList<string>? told,
        DateTimeOffset now, CancellationToken ct)
    {
        var user = alert.Reference.Parent.Parent;
        var at = Timestamp.FromDateTimeOffset(now);
        return Db.RunContendedAsync(async tx =>
        {
            DocumentReference[] targets = [.. notices.Select(n => user.Collection("notices").Document(n.Id))];
            var read = await tx.GetAllSnapshotsAsync([alert.Reference, .. targets], ct);
            var current = read.First(s => s.Reference.Equals(alert.Reference));
            if (!current.Exists || current.UpdateTime != alert.Version || !current.GetValue<bool>("active") ||
                read.Any(s => s.Exists && !s.Reference.Equals(alert.Reference))) return false;
            foreach (var (notice, target) in notices.Zip(targets))
                tx.Create(target, Notice(alert.Owner, alert.Rule, alert.Ticker, alert.Id, notice, at));
            var change = new Dictionary<string, object> { ["lastFiredAt"] = at, ["firedValue"] = value };
            if (rests) change["active"] = false;
            tx.Update(alert.Reference, change);
            if (told != null)
                tx.Set(Receipt(user, alert.Id), new { ownerId = alert.Owner, events = told.TakeLast(MaxReceipts).ToArray(), updatedAt = at });
            return true;
        }, ct);
    }

    private static Dictionary<string, object?> Notice(string owner, string kind, string? ticker, string? alert, AlertNotice notice, Timestamp at) => new()
    {
        ["ownerId"] = owner,
        ["kind"] = kind,
        ["ticker"] = ticker,
        ["title"] = notice.Title,
        ["body"] = notice.Body,
        ["price"] = notice.Price,
        ["tradedAt"] = notice.TradedAt is { } traded ? Timestamp.FromDateTimeOffset(traded) : null,
        ["alertId"] = alert,
        ["createdAt"] = at,
        ["readAt"] = null
    };

    /// Told once to each owner, even if the notice is deleted.
    internal Task TellLimitAsync(string owner, DateTimeOffset now, CancellationToken ct)
    {
        var user = Db.Collection("users").Document(owner);
        var at = Timestamp.FromDateTimeOffset(now);
        return Db.RunContendedAsync(async tx =>
        {
            var receipt = Receipt(user, LimitReceipt);
            if ((await tx.GetSnapshotAsync(receipt, ct)).Exists) return;
            tx.Set(user.Collection("notices").Document(LimitNotice), Notice(owner, AlertRules.LimitKind, null, null, new(LimitNotice,
                $"Limite de {AlertRules.MaxActive} alertas ativos",
                $"Só os {AlertRules.MaxActive} alertas ativos mais antigos são avaliados. Desative ou apague alguns para incluir os mais novos.", null, null), at));
            tx.Create(receipt, new { ownerId = owner, updatedAt = at });
        }, ct);
    }

    /// The app lists up to this many. The oldest leave.
    internal async Task TrimAsync(string owner, CancellationToken ct)
    {
        var notices = Db.Collection("users").Document(owner).Collection("notices");
        var extra = ((await notices.Count().GetSnapshotAsync(ct)).Count ?? 0) - MaxNotices;
        if (extra <= 0) return;
        var batch = Db.StartBatch();
        foreach (var old in (await notices.OrderBy("createdAt").Limit((int)Math.Min(extra, MaxTrim)).GetSnapshotAsync(ct)).Documents) batch.Delete(old.Reference);
        await batch.CommitAsync(ct);
    }

    /// The browsers and the Android devices. One of another platform stays, and is not sent to.
    internal async Task<IReadOnlyList<PushDevice>> DevicesAsync(string owner, CancellationToken ct)
    {
        var devices = await Db.Collection("users").Document(owner).Collection("devices").Limit(MaxDevices).GetSnapshotAsync(ct);
        return [.. devices.Documents.Where(d => d.TryGetValue<string>("ownerId", out var of) && of == owner &&
                d.TryGetValue<string>("platform", out var platform) && platform is "web" or "android" && d.TryGetValue<string>("token", out var token) && !string.IsNullOrWhiteSpace(token))
            .Select(d => new PushDevice(d.GetValue<string>("token"), d.Reference, d.UpdateTime!.Value))];
    }

    /// Off without the document, or when it is not of its owner. One that says something else than on or off fails.
    internal async Task<bool> StreetModeAsync(string owner, CancellationToken ct)
    {
        var street = await Db.Collection("users").Document(owner).Collection("safety").Document("street").GetSnapshotAsync(ct);
        return street.Exists && street.TryGetValue<string>("ownerId", out var of) && of == owner && street.GetValue<bool>("enabled");
    }

    /// On without the profile or without the choice, as in the app. One that says something else than on or off fails.
    internal async Task<bool> AnalyticsEnabledAsync(string owner, CancellationToken ct)
    {
        // Only the field: the profile has the name and the e-mail.
        var profile = (await Db.GetAllSnapshotsAsync([Db.Collection("users").Document(owner)], new FieldMask("analyticsEnabled"), ct)).Single();
        return !profile.Exists || !profile.ContainsField("analyticsEnabled") || profile.GetValue<bool>("analyticsEnabled");
    }

    /// Unless the app gave the device another token meanwhile.
    internal async Task ForgetAsync(PushDevice device, CancellationToken ct)
    {
        try { await device.Reference.DeleteAsync(Precondition.LastUpdated(device.Version), ct); }
        catch (Grpc.Core.RpcException ex) when (ex.StatusCode is Grpc.Core.StatusCode.FailedPrecondition or Grpc.Core.StatusCode.NotFound) { }
    }
}
