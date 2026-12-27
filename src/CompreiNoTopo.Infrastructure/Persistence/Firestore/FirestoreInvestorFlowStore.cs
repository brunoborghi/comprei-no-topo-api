using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.Abstractions;
using Google.Cloud.Firestore;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

[FirestoreData]
public sealed record FlowSession
{
    [FirestoreProperty] public string Date { get; init; } = "";
    [FirestoreProperty] public string Source { get; init; } = "";
    [FirestoreProperty] public double ForeignMn { get; init; }
    [FirestoreProperty] public double InstitutionalMn { get; init; }
    [FirestoreProperty] public double IndividualMn { get; init; }
    [FirestoreProperty] public double OthersMn { get; init; }

    internal InvestorFlowPoint Point() => new(Date, ForeignMn, InstitutionalMn, IndividualMn, OthersMn);
    internal static FlowSession From(string source, InvestorFlowPoint p) => new()
    {
        Source = source,
        Date = p.Date,
        ForeignMn = p.ForeignMn,
        InstitutionalMn = p.InstitutionalMn,
        IndividualMn = p.IndividualMn,
        OthersMn = p.OthersMn
    };
}

[FirestoreData]
public sealed class FlowHistory
{
    [FirestoreProperty] public List<FlowSession> Sessions { get; init; } = [];
    [FirestoreProperty] public List<string> MissingSessions { get; init; } = [];
    [FirestoreProperty] public string UpdatedAt { get; init; } = "";
    [FirestoreProperty] public bool Retained { get; init; }
    public string? Latest => Sessions.LastOrDefault()?.Date;

    internal FlowHistory Merge(string source, List<InvestorFlowPoint> points, string collected)
    {
        static int Rank(string name) => name switch { "b3_bdi" => 3, "dadosdemercado_api" => 2, _ => 1 };
        var rows = Sessions.ToDictionary(p => p.Date);
        foreach (var point in points)
        {
            if (!rows.TryGetValue(point.Date, out var old) || Rank(source) >= Rank(old.Source))
                rows[point.Date] = FlowSession.From(source, point);
        }
        var ordered = rows.Values.OrderBy(x => x.Date, StringComparer.Ordinal).TakeLast(2520).ToList();
        var current = points.Count > 0 && points[^1].Date == ordered[^1].Date;
        var changed = !ordered.SequenceEqual(Sessions);
        return new FlowHistory
        {
            Sessions = ordered,
            MissingSessions = MissingSessions.Where(d => !rows.ContainsKey(d) &&
                (ordered.Count < 2520 || string.CompareOrdinal(d, ordered[0].Date) >= 0)).ToList(),
            UpdatedAt = changed ? collected : UpdatedAt,
            Retained = source == "dump" && (!current || !changed) ? Retained : !current
        };
    }
}

public sealed class FirestoreInvestorFlowStore(FirestoreDbFactory factory)
{
    public bool IsConfigured => factory.IsConfigured;
    private DocumentReference History => factory.GetRequiredDb().Document("market/shared/investorFlow/daily");

    private static FlowHistory Decode(DocumentSnapshot doc) =>
        doc.Exists ? doc.ConvertTo<FlowHistory>() : new FlowHistory();

    internal async Task<FlowHistory> ReadAsync(CancellationToken ct) =>
        Decode(await History.GetSnapshotAsync(ct));

    // A bounded, shared document keeps a cold read to one RPC. Concurrent revisions
    // and historical imports merge inside the transaction, never replacing a whole window.
    internal Task<FlowHistory> SaveAsync(string source, List<InvestorFlowPoint> points,
        DateTimeOffset collected, CancellationToken ct, JobPublication? publication = null)
    {
        var doc = History;
        return doc.Database.RunTransactionAsync(async tx =>
        {
            var saved = Decode(await tx.GetSnapshotAsync(doc, ct));
            if (saved.Sessions.Count == 0 && points.Count == 0) return saved;
            if (DateTimeOffset.TryParse(saved.UpdatedAt, out var stamp) && stamp > collected) return saved;
            var merged = saved.Merge(source, points, collected.ToString("O"));
            if (publication != null)
            {
                if (merged.Retained || points.Count == 0 || !DateOnly.TryParseExact(merged.Latest, "yyyy-MM-dd", out var last) ||
                    last < DateOnly.FromDateTime(collected.UtcDateTime).AddDays(-7))
                {
                    // A cold reader must see the outage. Do not advance the data
                    // cursor or replace any session until the provider recovers.
                    var run = await JobReservations.CheckAsync(tx, doc.Database, publication.Lease, ct);
                    if (run.GetValue<List<string>>("cursor").Contains(publication.Id)) return saved;
                    if (!publication.Lease.Rehearsal && saved.Sessions.Count > 0 && !saved.Retained)
                        tx.Update(doc, nameof(FlowHistory.Retained), true);
                    return new FlowHistory
                    {
                        Sessions = saved.Sessions,
                        MissingSessions = saved.MissingSessions,
                        UpdatedAt = saved.UpdatedAt,
                        Retained = true
                    };
                }
                if (!await JobReservations.StageAsync(tx, doc.Database, publication, ct))
                    return publication.Lease.Rehearsal ? merged : saved;
            }
            if (saved.Retained != merged.Retained || !saved.Sessions.SequenceEqual(merged.Sessions))
                tx.Set(doc, merged);
            return merged;
        }, cancellationToken: ct);
    }
}
