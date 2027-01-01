using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CompreiNoTopo.Application.DTOs;

public sealed record LetterItem(string FindingId, string Text);

/// Week is the ISO one, as in 2027-S01. FindingIds has what was sent to the model, and no number of it.
public sealed record WeeklyLetter(string Week, string Opening, IReadOnlyList<LetterItem> Items, string Closing,
    IReadOnlyList<string> FindingIds, string Model, bool UsedFallback, DateTimeOffset GeneratedAt);

public sealed record LettersResponse(IReadOnlyList<WeeklyLetter> Letters);

/// Revision is the one of the portfolio the text speaks about.
public sealed record StoredAnswer(string Question, string Revision, string Text, string Model, DateTimeOffset GeneratedAt);

/// Verdict is "standing", "doubt", "broken" or "unknown". Reference is the period of the public data it was checked against.
public sealed record ThesisVerdict(string Verdict, string? Reason, string? Reference, DateTimeOffset CheckedAt, string? Model);

/// The last five are null until the thesis is checked.
public sealed record Thesis(string Ticker, string Text, int Version, DateTimeOffset UpdatedAt,
    string? Verdict = null, string? Reason = null, string? Reference = null, DateTimeOffset? CheckedAt = null, string? Model = null);

public sealed record ThesesResponse(IReadOnlyList<Thesis> Theses);

/// BaseVersion is the version the edit was made on. A new thesis has none.
public sealed record SaveThesisRequest(string? Text, int? BaseVersion = null);

public enum ThesisOutcome { Saved, Conflict, TooMany, InvalidTicker, InvalidText }

/// The thesis is there only when it was saved.
public sealed record ThesisSaved(ThesisOutcome Outcome, Thesis? Thesis = null);

public sealed record SeenFindingsRequest(IReadOnlyList<string?>? Ids);

public sealed record SeenFindingsResponse(IReadOnlyList<string> Ids);

/// Of the investor who asks. TotalExhausted says that the platform reached its own limit, without the number.
public sealed record AiBudgetResponse(string Day, int Used, int Limit, int Remaining, bool TotalExhausted);

public sealed record EarningsNote(string Ticker, string EndDate, string Headline, IReadOnlyList<string> Changes, string Watch,
    string Model, DateTimeOffset GeneratedAt);

/// Why a request was refused. Reason is for the program and Error for the person. Scope comes only with "daily_limit".
public sealed record InsightRefusal(string Reason, string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null);

// Free of type: what is malformed is left out and never fails the request.

public sealed record WriteLetterRequest(JsonElement? Findings = null, JsonElement? Journey = null, bool? Playful = null);

/// Without a letter, Reason is "nothing_to_say".
public sealed record LetterResponse(WeeklyLetter? Letter, bool Stored,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

/// Revision is the one of the portfolio the facts were calculated from.
public sealed record ExplainRequest(string? Question, long? Revision, JsonElement? Facts = null);

public sealed record ExplanationResponse(string Text, bool Stored, string Model, DateTimeOffset GeneratedAt);

/// Force asks the model again about the same period.
public sealed record CheckThesisRequest(bool? Force = null);

public sealed record EarningsNoteResponse(EarningsNote Note, bool Stored);

/// What is left of what the app sent, ready for the model. Without findings there is a journey.
public sealed record LetterFacts(IReadOnlyList<string> FindingIds, JsonArray Findings, JsonObject? Journey);

public sealed record LetterDraft(string Opening, IReadOnlyList<LetterItem> Items, string Closing, string Model, bool UsedFallback);

public sealed record TextDraft(string Text, string Model);

/// Verdict is "standing", "doubt" or "broken".
public sealed record VerdictDraft(string Verdict, string Reason, string Model);

public sealed record NoteDraft(string Headline, IReadOnlyList<string> Changes, string Watch, string Model);
