using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.Abstractions;

/// What the AI wrote for one investor, the theses and the findings already seen. Every member takes the owner of the token.
/// Each one throws FirestoreUnavailableException when the store does not answer.
public interface IInsightStore
{
    /// The most recent first.
    Task<IReadOnlyList<WeeklyLetter>> ReadLettersAsync(string uid, int limit, CancellationToken ct);
    Task<WeeklyLetter?> ReadLetterAsync(string uid, string week, CancellationToken ct);
    /// The letter of the week after this call: the one given, or the one another request stored first.
    Task<WeeklyLetter> AddLetterAsync(string uid, WeeklyLetter letter, CancellationToken ct);

    Task<StoredAnswer?> ReadAnswerAsync(string uid, string question, CancellationToken ct);
    /// Replaces the one of the same question.
    Task SaveAnswerAsync(string uid, StoredAnswer answer, CancellationToken ct);

    /// In order of ticker.
    Task<IReadOnlyList<Thesis>> ReadThesesAsync(string uid, CancellationToken ct);
    /// Without a base version it only creates. Another text takes the verdict away.
    Task<ThesisSaved> SaveThesisAsync(string uid, string ticker, string text, int? baseVersion, DateTimeOffset now, CancellationToken ct);
    /// Null when the thesis is gone or is not of this version anymore: a verdict is about one text.
    Task<Thesis?> SaveVerdictAsync(string uid, string ticker, int version, ThesisVerdict verdict, CancellationToken ct);
    Task DeleteThesisAsync(string uid, string ticker, CancellationToken ct);

    /// The most recent first.
    Task<IReadOnlyList<string>> ReadSeenAsync(string uid, CancellationToken ct);
    /// Joins these to the stored ones and answers with the result.
    Task<IReadOnlyList<string>> MarkSeenAsync(string uid, IReadOnlyList<string> ids, DateTimeOffset now, CancellationToken ct);
}

/// How many times a day the model can be asked, for one investor and for everybody. The day is the one of UTC.
public interface IAiBudget
{
    /// Counts one call about to be sent, or throws DailyLimitException and counts nothing.
    Task TakeAsync(string uid, CancellationToken ct);
    Task<AiBudgetResponse> ReadAsync(string uid, CancellationToken ct);
}

/// Notes made only of public data, the same for every investor.
public interface ISharedNotes
{
    Task<EarningsNote?> ReadAsync(string ticker, CancellationToken ct);
    /// Replaces the one of the ticker, unless the stored one is of a later period.
    Task SaveAsync(EarningsNote note, CancellationToken ct);
}

/// The limit of the day. The one of the pace, by minute, never comes with this reason.
public sealed class DailyLimitException(string scope) : AnalysisUnavailableException(429, scope == Owner
    ? "Você usou todas as análises de IA de hoje. O limite recomeça às 21h de Brasília."
    : "O limite diário de IA da plataforma foi atingido. Ele recomeça às 21h de Brasília.")
{
    public const string Reason = "daily_limit", Owner = "owner", Total = "total";
    public string Scope { get; } = scope;
}
