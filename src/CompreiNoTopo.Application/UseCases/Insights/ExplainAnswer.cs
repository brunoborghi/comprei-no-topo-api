using System.Collections.Frozen;
using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;

namespace CompreiNoTopo.Application.UseCases.Insights;

public enum ExplanationOutcome { Answered, UnknownQuestion, StaleRevision, NoFacts }

/// The explanation is there only when it was answered.
public sealed record Explained(ExplanationOutcome Outcome, ExplanationResponse? Explanation = null);

/// One explanation for each question, kept while the portfolio is of the same revision.
public sealed class ExplainAnswer(IInsightStore store, IInsightWriter writer, IAiBudget budget, QueryPortfolioOverview overview, TimeProvider clock)
{
    public static readonly FrozenSet<string> Questions = new[]
    {
        "income_sources", "concentration", "goal_gap", "month_movers", "versus_indexes", "market_drop"
    }.ToFrozenSet(StringComparer.Ordinal);

    public async Task<Explained> ExecuteAsync(string uid, ExplainRequest body, CancellationToken ct)
    {
        if (body.Question is not { } question || !Questions.Contains(question)) return new(ExplanationOutcome.UnknownQuestion);
        var current = (await overview.SummaryAsync(uid, ct)).Revision;
        if (body.Revision != current) return new(ExplanationOutcome.StaleRevision);
        var revision = current.ToString(CultureInfo.InvariantCulture);
        if (await store.ReadAnswerAsync(uid, question, ct) is { } stored && stored.Revision == revision)
            return Answer(stored, true);
        if (writer.ReadAnswerFacts(question, body.Facts) is not { } facts) return new(ExplanationOutcome.NoFacts);

        await budget.TakeAsync(uid, ct);
        var draft = await writer.ExplainAsync(question, facts, ct);
        var answer = new StoredAnswer(question, revision, draft.Text, draft.Model, clock.GetUtcNow());
        await store.SaveAnswerAsync(uid, answer, ct);
        return Answer(answer, false);
    }

    private static Explained Answer(StoredAnswer answer, bool stored) =>
        new(ExplanationOutcome.Answered, new(answer.Text, stored, answer.Model, answer.GeneratedAt));
}
