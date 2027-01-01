using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Application.UseCases.Portfolio;

namespace CompreiNoTopo.Application.UseCases.Insights;

public enum ThesisCheckOutcome { Stored, Generated, Unknown, NoThesis, NotOwned, Changed }

/// The thesis is there only in the first three.
public sealed record ThesisChecked(ThesisCheckOutcome Outcome, Thesis? Thesis = null);

/// Checks the sentence of the investor against public data of the asset, once for each period of it.
public sealed class CheckThesis(IInsightStore store, IInsightWriter writer, IAiBudget budget, QueryPortfolioOverview overview,
    IFinancialStatementsReader statements, IRealEstateFundReader funds, TimeProvider clock)
{
    public const string Unknown = "unknown";
    private const int PageSize = 250;

    public async Task<ThesisChecked> ExecuteAsync(string uid, string ticker, bool force, CancellationToken ct)
    {
        if (ManageTheses.Key(ticker) is not { } key || await store.ReadThesisAsync(uid, key, ct) is not { } thesis)
            return new(ThesisCheckOutcome.NoThesis);
        if (await ClassAsync(uid, key, ct) is not { } assetClass) return new(ThesisCheckOutcome.NotOwned);

        var (facts, covered) = await ReadAsync(key, assetClass, ct);
        if (facts is null)
        {
            // The source may only be out for a while. What was checked before is still the last thing known.
            if (covered && thesis.Reference is not null) return new(ThesisCheckOutcome.Stored, thesis);
            return await SaveAsync(ThesisCheckOutcome.Unknown, new(Unknown, null, null, clock.GetUtcNow(), null));
        }
        if (!force && thesis.Reference == facts.Reference) return new(ThesisCheckOutcome.Stored, thesis);

        await budget.TakeAsync(uid, ct);
        var draft = await writer.CheckThesisAsync(thesis.Text, facts.Data, ct);
        return await SaveAsync(ThesisCheckOutcome.Generated, new(draft.Verdict, draft.Reason, facts.Reference, clock.GetUtcNow(), draft.Model));

        async Task<ThesisChecked> SaveAsync(ThesisCheckOutcome outcome, ThesisVerdict verdict) =>
            await store.SaveVerdictAsync(uid, key, thesis.Version, verdict, ct) is { } saved ? new(outcome, saved) : new(ThesisCheckOutcome.Changed);
    }

    /// Covered says that the class has public data, even when it did not come now.
    private async Task<(PublicFacts.Reading? Facts, bool Covered)> ReadAsync(string ticker, string assetClass, CancellationToken ct) => assetClass switch
    {
        "Ações BR" => ((await statements.ReadAsync(ticker, StatementPeriod.Quarterly, ct)).Value is { } report ? PublicFacts.Company(ticker, report) : null, true),
        "FIIs" => ((await funds.ReadAsync(ticker, ct)).Value is { } fund ? PublicFacts.Fund(ticker, fund) : null, true),
        _ => (null, false)
    };

    /// Null when the investor does not hold it.
    private async Task<string?> ClassAsync(string uid, string ticker, CancellationToken ct)
    {
        var revision = (await overview.SummaryAsync(uid, ct)).Revision;
        for (string? after = null; ;)
        {
            var page = await overview.PositionsAsync(uid, revision, PageSize, after, ct)
                ?? throw new PortfolioConflictException("Página de posições incompatível com a carteira.");
            if (page.Items.FirstOrDefault(a => a.Quantity > 0 && BrapiSymbols.Canonical(a.Ticker) == ticker) is { } held) return held.AssetClass;
            if ((after = page.NextAfter) is null) return null;
        }
    }
}
