using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Insights;

/// One letter a week for each investor. The stored one is served without asking the model.
public sealed class WriteLetter(IInsightStore store, IInsightWriter writer, IAiBudget budget, TimeProvider clock)
{
    public const string NothingToSay = "nothing_to_say";
    private static readonly TimeZoneInfo SaoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    /// The ISO week in Brasília, as in 2026-S53. The year is the one of the week, not the one of the day.
    public static string Week(DateTimeOffset instant)
    {
        var day = TimeZoneInfo.ConvertTime(instant, SaoPaulo).DateTime;
        return string.Create(CultureInfo.InvariantCulture, $"{ISOWeek.GetYear(day):D4}-S{ISOWeek.GetWeekOfYear(day):D2}");
    }

    public async Task<LetterResponse> ExecuteAsync(string uid, WriteLetterRequest body, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var week = Week(now);
        if (await store.ReadLetterAsync(uid, week, ct) is { } stored) return new(stored, true);
        if (writer.ReadLetterFacts(body) is not { } facts) return new(null, false, NothingToSay);

        // This week has none, so the most recent is the one before.
        var before = (await store.ReadLettersAsync(uid, 1, ct)).FirstOrDefault()?.FindingIds ?? [];
        await budget.TakeAsync(uid, ct);
        var draft = await writer.WriteLetterAsync(facts, [.. facts.FindingIds.Intersect(before, StringComparer.Ordinal)], body.Playful == true, ct);
        var letter = new WeeklyLetter(week, draft.Opening, draft.Items, draft.Closing, facts.FindingIds, draft.Model, draft.UsedFallback, now);
        var kept = await store.AddLetterAsync(uid, letter, ct);
        return new(kept, !ReferenceEquals(kept, letter));
    }
}
