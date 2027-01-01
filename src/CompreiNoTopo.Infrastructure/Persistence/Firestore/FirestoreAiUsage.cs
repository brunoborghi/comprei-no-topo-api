using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using Google.Cloud.Firestore;
using Grpc.Core;

namespace CompreiNoTopo.Infrastructure.Persistence.Firestore;

/// One document for each UTC day, with the counts by route and model and nothing else.
public sealed class FirestoreAiUsage(FirestoreDbFactory factory, TimeProvider clock) : IAiUsageReader
{
    internal const int DaysKept = 90, CutAtOnce = 10;
    private DateOnly _cut;

    internal static CollectionReference Days(FirestoreDb db) =>
        db.Collection("market").Document("shared").Collection("usage").Document("ai").Collection("days");

    private DateOnly Today => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    internal static string Text(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async Task RecordAsync(IReadOnlyList<AiUsageEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0 || !factory.IsConfigured) return;
        var (days, today) = (Days(factory.GetRequiredDb()), Today);
        // The server adds, so that two instances do not lose a count and nothing is read.
        await days.Document(Text(today)).SetAsync(Payload(today, entries), SetOptions.MergeAll, ct);
        if (_cut == today) return;
        var old = await days.WhereLessThan("day", Text(today.AddDays(1 - DaysKept))).OrderBy("day").Limit(CutAtOnce).GetSnapshotAsync(ct);
        await Task.WhenAll(old.Documents.Select(d => d.Reference.DeleteAsync(cancellationToken: ct)));
        // With more to cut, the next record goes on.
        if (old.Count < CutAtOnce) _cut = today;
    }

    public async Task<IReadOnlyList<AiUsageDay>> ReadAsync(int days, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        try
        {
            var from = Text(Today.AddDays(1 - Math.Min(days, DaysKept)));
            var found = await Days(factory.GetRequiredDb()).WhereGreaterThanOrEqualTo("day", from).OrderBy("day").Limit(DaysKept).GetSnapshotAsync(ct);
            return [.. found.Documents.Select(d => Parse(d.Id, d.ToDictionary()))];
        }
        catch (RpcException error) when (error.StatusCode != StatusCode.Cancelled)
        {
            throw new FirestoreUnavailableException("O uso da IA não pôde ser lido. Tente novamente em instantes.");
        }
    }

    internal static Dictionary<string, object> Payload(DateOnly day, IReadOnlyList<AiUsageEntry> entries) => new()
    {
        ["day"] = Text(day),
        ["updatedAt"] = FieldValue.ServerTimestamp,
        ["routes"] = entries.GroupBy(e => e.Route).ToDictionary(r => r.Key, r => (object)r.ToDictionary(e => e.Model, e =>
        {
            var counts = new Dictionary<string, object>
            {
                ["calls"] = FieldValue.Increment(e.Calls),
                ["fallbacks"] = FieldValue.Increment(e.Fallbacks),
                ["failures"] = FieldValue.Increment(e.Failures)
            };
            // Without the field the tokens are not known, which is not zero.
            if (e.PromptTokens is { } prompt) counts["promptTokens"] = FieldValue.Increment(prompt);
            if (e.OutputTokens is { } output) counts["outputTokens"] = FieldValue.Increment(output);
            return (object)counts;
        }))
    };

    internal static AiUsageDay Parse(string day, IReadOnlyDictionary<string, object> data)
    {
        static Dictionary<string, object> Map(object? value) => value as Dictionary<string, object> ?? [];
        static long? Number(Dictionary<string, object> counts, string name) => counts.GetValueOrDefault(name) is long number ? number : null;
        return new(day, [.. Map(data.GetValueOrDefault("routes")).SelectMany(route => Map(route.Value).Select(model =>
        {
            var counts = Map(model.Value);
            int Count(string name) => (int)Math.Clamp(Number(counts, name) ?? 0, 0, int.MaxValue);
            return new AiUsageEntry(route.Key, model.Key, Count("calls"), Count("fallbacks"), Count("failures"),
                Number(counts, "promptTokens"), Number(counts, "outputTokens"));
        })).OrderBy(e => e.Route, StringComparer.Ordinal).ThenBy(e => e.Model, StringComparer.Ordinal)]);
    }
}
