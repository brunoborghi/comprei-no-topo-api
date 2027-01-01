using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Insights;

namespace CompreiNoTopo.Tests.Insights;

/// The same rules as the real store, by owner. The acceptance runs on both.
internal sealed class MemoryInsights : IInsightStore
{
    private readonly Dictionary<(string, string), WeeklyLetter> _letters = [];
    private readonly Dictionary<(string, string), StoredAnswer> _answers = [];
    private readonly Dictionary<(string, string), Thesis> _theses = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _seen = [];

    private static Task<T> Done<T>(T value) => Task.FromResult(value);

    private static IEnumerable<T> Of<T>(Dictionary<(string Owner, string), T> all, string uid) => all.Where(p => p.Key.Owner == uid).Select(p => p.Value);

    public Task<IReadOnlyList<WeeklyLetter>> ReadLettersAsync(string uid, int limit, CancellationToken ct) =>
        Done<IReadOnlyList<WeeklyLetter>>([.. Of(_letters, uid).OrderByDescending(l => l.Week, StringComparer.Ordinal).Take(limit)]);
    public Task<WeeklyLetter?> ReadLetterAsync(string uid, string week, CancellationToken ct) => Done(_letters.GetValueOrDefault((uid, week)));
    public Task<WeeklyLetter> AddLetterAsync(string uid, WeeklyLetter letter, CancellationToken ct)
    {
        _letters.TryAdd((uid, letter.Week), letter);
        return Done(_letters[(uid, letter.Week)]);
    }

    public Task<StoredAnswer?> ReadAnswerAsync(string uid, string question, CancellationToken ct) => Done(_answers.GetValueOrDefault((uid, question)));
    public Task SaveAnswerAsync(string uid, StoredAnswer answer, CancellationToken ct) => Done(_answers[(uid, answer.Question)] = answer);

    public Task<IReadOnlyList<Thesis>> ReadThesesAsync(string uid, CancellationToken ct) =>
        Done<IReadOnlyList<Thesis>>([.. Of(_theses, uid).OrderBy(t => t.Ticker, StringComparer.Ordinal)]);
    public Task<Thesis?> ReadThesisAsync(string uid, string ticker, CancellationToken ct) => Done(_theses.GetValueOrDefault((uid, ticker)));
    public Task<ThesisSaved> SaveThesisAsync(string uid, string ticker, string text, int? baseVersion, DateTimeOffset now, CancellationToken ct)
    {
        var stored = _theses.GetValueOrDefault((uid, ticker));
        if (stored?.Version != baseVersion) return Done(new ThesisSaved(ThesisOutcome.Conflict));
        if (stored is null && Of(_theses, uid).Count() >= ManageTheses.Kept) return Done(new ThesisSaved(ThesisOutcome.TooMany));
        if (stored?.Text != text) stored = _theses[(uid, ticker)] = new(ticker, text, (stored?.Version ?? 0) + 1, now);
        return Done(new ThesisSaved(ThesisOutcome.Saved, stored));
    }
    public Task<Thesis?> SaveVerdictAsync(string uid, string ticker, int version, ThesisVerdict v, CancellationToken ct)
    {
        if (_theses.GetValueOrDefault((uid, ticker)) is not { } stored || stored.Version != version) return Done<Thesis?>(null);
        return Done<Thesis?>(_theses[(uid, ticker)] = stored with { Verdict = v.Verdict, Reason = v.Reason, Reference = v.Reference, CheckedAt = v.CheckedAt, Model = v.Model });
    }
    public Task DeleteThesisAsync(string uid, string ticker, CancellationToken ct) => Done(_theses.Remove((uid, ticker)));

    public Task<IReadOnlyList<string>> ReadSeenAsync(string uid, CancellationToken ct) => Done(_seen.GetValueOrDefault(uid) ?? []);
    public Task<IReadOnlyList<string>> MarkSeenAsync(string uid, IReadOnlyList<string> ids, DateTimeOffset now, CancellationToken ct)
    {
        lock (_seen) return Done(_seen[uid] = TrackSeenFindings.Join(_seen.GetValueOrDefault(uid) ?? [], ids));
    }
}

/// The count in memory, with the limits of the settings.
internal sealed class MemoryBudget(Func<int> perOwner, Func<int> total) : IAiBudget
{
    private readonly Dictionary<string, int> _used = [];

    public Task TakeAsync(string uid, CancellationToken ct)
    {
        if (_used.Values.Sum() >= total()) throw new DailyLimitException(DailyLimitException.Total);
        if (_used.GetValueOrDefault(uid) >= perOwner()) throw new DailyLimitException(DailyLimitException.Owner);
        _used[uid] = _used.GetValueOrDefault(uid) + 1;
        return Task.CompletedTask;
    }

    public Task<AiBudgetResponse> ReadAsync(string uid, CancellationToken ct)
    {
        var used = _used.GetValueOrDefault(uid);
        return Task.FromResult(new AiBudgetResponse("2027-01-01", used, perOwner(), Math.Max(0, perOwner() - used), _used.Values.Sum() >= total()));
    }
}
