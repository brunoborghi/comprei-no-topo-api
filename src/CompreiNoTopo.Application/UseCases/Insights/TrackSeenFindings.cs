using System.Collections.Frozen;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Insights;

/// The findings the app calculates, by name. The closed list is the same for the letter.
public static class FindingKinds
{
    public static readonly FrozenSet<string> All = new[]
    {
        "asset_weight", "top_three", "sector_weight", "class_drift", "income_cut", "income_raise", "income_dependency",
        "twin_assets", "below_peak", "behind_cdi", "ex_date_soon", "thesis_changed", "vacancy_up"
    }.ToFrozenSet(StringComparer.Ordinal);

    public const int MaxId = 80;

    /// kind:subject:period, none of them empty.
    public static bool IsId(string? id) =>
        id is { Length: > 0 and <= MaxId } && !id.Any(char.IsControl) && id.Split(':') is { Length: 3 } parts &&
        All.Contains(parts[0]) && parts.All(p => !string.IsNullOrWhiteSpace(p));
}

public sealed class TrackSeenFindings(IInsightStore store, TimeProvider clock)
{
    public const int MaxAtOnce = 50, Kept = 200;

    public async Task<SeenFindingsResponse> ReadAsync(string uid, CancellationToken ct) => new(await store.ReadSeenAsync(uid, ct));

    public async Task<SeenFindingsResponse> MarkAsync(string uid, SeenFindingsRequest body, CancellationToken ct)
    {
        string[] ids = [.. (body.Ids ?? []).Take(MaxAtOnce).Where(FindingKinds.IsId).Select(id => id!).Distinct(StringComparer.Ordinal)];
        return new(ids.Length == 0 ? await store.ReadSeenAsync(uid, ct) : await store.MarkSeenAsync(uid, ids, clock.GetUtcNow(), ct));
    }

    /// The marked ones come first, as the most recent.
    public static IReadOnlyList<string> Join(IEnumerable<string> stored, IEnumerable<string> marked) =>
        [.. marked.Concat(stored).Distinct(StringComparer.Ordinal).Take(Kept)];
}
