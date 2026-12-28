using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using Google.Cloud.Firestore;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public class PlanQuoteStoreTests
{
    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Operations")]
    [IntegrationFact("TEST_OPERATIONS")]
    public async Task QuotesAreReadWithTheBookOnlyWhenTheRevisionAnnouncesThem()
    {
        Assert.Equal("127.0.0.1:18587", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = deadline.Token;
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-plan-" + Guid.NewGuid().ToString("N")[..12],
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        const string uid = "synthetic", plan = "PREV-X";
        var user = db.Collection("users").Document(uid);
        var state = user.Collection("consolidated").Document("revision");
        var quotes = user.Collection("planQuotes").Document(FirestorePortfolioRepository.PlanQuoteId(plan));
        var repo = new FirestorePortfolioRepository(db);
        var clock = new Clock();
        var reconcile = new ReconcilePortfolioUseCase(repo, repo, repo, clock: clock);

        var (ok, error, _) = await new AddTransactionUseCase(repo, repo, repo, clock: clock).ExecuteAsync(uid,
            new AddTransactionRequest("2026-10-31", "Fluxo externo", "Aporte", plan, "Previdência / Outros", 100, 10, 1000), ct);
        Assert.True(ok, error);
        await quotes.SetAsync(new Dictionary<string, object>
        {
            ["ownerId"] = uid,
            ["ticker"] = plan,
            ["quotes"] = new Dictionary<string, object> { ["2026-10-31"] = "10.0000", ["2026-11-30"] = "12.0000" }
        }, cancellationToken: ct);

        // Without the mark the collection is not queried, and the stored document changes nothing.
        var unmarked = await repo.ReadCompleteAsync(uid, ct);
        Assert.Empty(unmarked.PlanQuotes);
        Assert.Equal("current", unmarked.Coverage!.Status);

        await state.UpdateAsync(FirestorePortfolioRepository.PlanQuotesFlag, true, cancellationToken: ct);
        var marked = await repo.ReadCompleteAsync(uid, ct);
        Assert.Equal(2, marked.PlanQuotes.Count);
        Assert.All(marked.PlanQuotes, q => Assert.Equal((uid, plan), (q.OwnerId, q.Ticker)));

        await reconcile.ExecuteAsync(uid, ct);
        var valued = (await repo.ReadCompleteAsync(uid, ct)).RequireCurrent();
        var asset = Assert.Single(valued.Assets);
        Assert.Equal(1200, asset.BalanceBrl);
        Assert.Equal("plan_quote", asset.Pricing!.Method);
        // Every publication rewrites the revision document and must keep the mark.
        Assert.True((await state.GetSnapshotAsync(ct)).GetValue<bool>(FirestorePortfolioRepository.PlanQuotesFlag));
        Assert.Equal(2, valued.PlanQuotes.Count);

        // A quote changed outside a publication invalidates the read token of the earlier snapshot.
        await quotes.UpdateAsync(new Dictionary<FieldPath, object> { [new("quotes", "2026-11-30")] = "13.0000" },
            cancellationToken: ct);
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            repo.PublishProjectionAsync(valued, valued.Assets, valued.ConsolidatedSummary!, null, ct));

        await quotes.UpdateAsync("ownerId", "other", cancellationToken: ct);
        await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, ct));
    }
}
