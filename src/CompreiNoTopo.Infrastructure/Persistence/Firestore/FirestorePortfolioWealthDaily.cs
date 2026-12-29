using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Domain.Services;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

public sealed partial class FirestorePortfolioRepository
{
    internal const int WealthDailyLimit = 400_000;

    private static DocumentReference WealthDaily(DocumentReference user) =>
        user.Collection("consolidated").Document("wealthDaily");

    // Every summary calculated with days has a drawdown, so the summary already read says whether
    // its publication stored a series. This saves a read, and a delete where there is nothing.
    private static bool HasWealthDaily(DocumentSnapshot summary) => summary.Exists &&
        summary.ContainsField("maxDrawdown") && !summary.ContainsField("wealthDailyUnavailable");

    // Parallel lists, one position per day. Null when there is nothing to store or it is too large.
    internal static Dictionary<string, object>? EncodeWealthDaily(string uid, long revision, IReadOnlyList<WealthDay> days)
    {
        if (days.Count == 0) return null;
        List<int> Marked(Func<WealthDay, bool> match) => Enumerable.Range(0, days.Count).Where(i => match(days[i])).ToList();
        var fields = new Dictionary<string, object>
        {
            ["ownerId"] = uid,
            ["projectionRevision"] = revision,
            ["from"] = days[0].Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["through"] = days[^1].Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["days"] = days.Select(d => d.Date.Year * 10000 + d.Date.Month * 100 + d.Date.Day).ToList(),
            ["balanceBrl"] = days.Select(d => (double)d.BalanceBrl).ToList(),
            ["netFlowBrl"] = days.Select(d => (double)d.NetFlowBrl).ToList(),
            ["estimated"] = Marked(d => d.Estimated),
            ["adjusted"] = Marked(d => d.Adjusted)
        };
        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fields).Length > WealthDailyLimit ? null : fields;
    }

    // A document without days was only carried to another revision. It holds no series.
    internal static WealthDailySeries? DecodeWealthDaily(IReadOnlyDictionary<string, object> data, string uid)
    {
        static PortfolioConflictException Invalid() => new("Série diária inválida. Reconcilie a carteira.");
        if (data.GetValueOrDefault("ownerId") as string != uid) throw Invalid();
        if (!data.ContainsKey("days")) return null;
        List<object> List(string field) => data.GetValueOrDefault(field) as List<object> ?? throw Invalid();
        List<object> days = List("days"), balances = List("balanceBrl"), flows = List("netFlowBrl");
        HashSet<object> estimated = [.. List("estimated")], adjusted = [.. List("adjusted")];
        if (data.GetValueOrDefault("projectionRevision") is not long revision || days.Count == 0 ||
            data.GetValueOrDefault("from") is not string from || data.GetValueOrDefault("through") is not string through ||
            balances.Count != days.Count || flows.Count != days.Count) throw Invalid();
        var points = new List<WealthDailyPoint>(days.Count);
        for (var i = 0; i < days.Count; i++)
        {
            if (days[i] is not long day || !TryToDouble(balances[i], out var balance) || !double.IsFinite(balance) ||
                !TryToDouble(flows[i], out var flow) || !double.IsFinite(flow)) throw Invalid();
            points.Add(new($"{day / 10000:D4}-{day / 100 % 100:D2}-{day % 100:D2}", balance, flow,
                estimated.Contains((long)i), adjusted.Contains((long)i)));
        }
        return new(uid, revision, from, through, points);
    }

    // The holder's own document and nothing else: the caller compares the revision with the book it has.
    public async Task<WealthDailySeries?> ReadWealthDailyAsync(string owner, CancellationToken ct)
    {
        var doc = await WealthDaily(UserDoc(database(), owner)).GetSnapshotAsync(ct);
        return doc.Exists ? DecodeWealthDaily(doc.ToDictionary(), owner) : null;
    }
}
