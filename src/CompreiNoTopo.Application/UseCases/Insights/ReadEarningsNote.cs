using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;

namespace CompreiNoTopo.Application.UseCases.Insights;

/// The last quarter of a company in plain words. It is made only of public data, so the first who asks writes it for everybody.
public sealed class ReadEarningsNote(ISharedNotes notes, IInsightWriter writer, IAiBudget budget, IFinancialStatementsReader statements, TimeProvider clock)
{
    /// Not a Brazilian share.
    public const string Unsupported = "unsupported";

    public async Task<SourceReading<EarningsNoteResponse>> ExecuteAsync(string uid, string ticker, CancellationToken ct)
    {
        if (!MarketSymbols.IsValidB3Ticker(ticker)) return new(Unsupported);
        var reading = await statements.ReadAsync(ticker, StatementPeriod.Quarterly, ct);
        if (reading.Value is not { } report) return new(reading.Reason ?? ReadingReasons.NotAvailable);
        // A receipt of a foreign company comes without amounts, for its currency is not known.
        if (report.Reasons?.ContainsKey("amounts") == true) return new(Unsupported);
        if (PublicFacts.Earnings(ticker, report) is not { } facts) return new(ReadingReasons.NotAvailable);
        // Another instance may have read a later quarter already.
        if (await notes.ReadAsync(ticker, ct) is { } stored && string.CompareOrdinal(stored.EndDate, facts.Reference) >= 0)
            return new EarningsNoteResponse(stored, true);

        await budget.TakeAsync(uid, ct);
        var draft = await writer.SummarizeEarningsAsync(facts.Data, ct);
        var note = new EarningsNote(ticker, facts.Reference, draft.Headline, draft.Changes, draft.Watch, draft.Model, clock.GetUtcNow());
        await notes.SaveAsync(note, ct);
        return new EarningsNoteResponse(note, false);
    }
}
