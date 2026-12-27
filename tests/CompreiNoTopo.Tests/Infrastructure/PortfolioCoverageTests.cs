using System.Diagnostics;
using System.Text.Json;
using Google.Cloud.Firestore;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Infrastructure.Persistence.Firestore;
using CompreiNoTopo.Tests.Application;
using Xunit;

namespace CompreiNoTopo.Tests.Infrastructure;

public sealed class PortfolioCoverageTests
{
    [Theory]
    [InlineData(false, 0, 250)]
    [InlineData(true, 1, 250)]
    [InlineData(true, 0, 5001)]
    public async Task UnknownOrRejectedCoverageBlocksOperations(bool complete, int rejected, int count)
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        for (int n = 0; n < 250; n++)
            repo.Transactions.Add(new($"tx{n}", "test", "2025-01-01", "Negociação", "Compra", "TEST3", "Ações BR", 1, 10, 10, 0, "Confirmado", ""));
        repo.CoverageOverride = new(17, 17, count, 0, rejected, complete, "current");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new ExportPortfolioUseCase(repo).ExecuteAsync("test", "json", default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new ResetPortfolioUseCase(repo, repo).ExecuteAsync("test", new("ZERAR"), default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync("test", default));
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new DeleteTransactionUseCase(repo, repo, repo).ExecuteAsync("test", "tx0", default));
        Assert.False(repo.ResetCalled);
        Assert.Equal(17, repo.Revision);
        Assert.Equal(250, repo.Transactions.Count);
    }

    [Fact]
    public async Task StaleSummaryIsNeverReturned()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        repo.CoverageOverride = new(18, 17, 0, 0, 0, true, "current");
        await Assert.ThrowsAsync<PortfolioConflictException>(() => new GetPortfolioUseCase(repo).ExecuteAsync("test", default));
    }

    [Fact]
    public async Task DeleteLastTransactionPublishesEmptySummary()
    {
        var repo = new PortfolioUseCasesTests.FakePortfolioRepository();
        var add = await new AddTransactionUseCase(repo, repo, repo).ExecuteAsync("test",
            new("2025-01-10", "Negociação", "Compra", "TEST3", "Ações BR", 1, 38, 38), default);
        Assert.True(add.Ok);
        Assert.Equal(38, repo.Summary!.TotalInvestedBrl);
        await new DeleteTransactionUseCase(repo, repo, repo).ExecuteAsync("test", repo.Transactions.Single().Id, default);
        Assert.Empty(repo.Assets);
        Assert.Equal(0, repo.Summary!.TotalInvestedBrl);
        Assert.Equal(19, repo.Revision);
    }

    [Fact]
    public async Task ConcurrentDeletionStopsAtPageBoundary()
    {
        int revision = 17;
        int fetched = 0;
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            FirestorePortfolioRepository.DrainPagesAsync<string>(cursor =>
            {
                fetched++;
                revision++; // Concurrent deletion after the first 250 documents.
                return Task.FromResult<IReadOnlyList<string>>(Enumerable.Range(1, 250).Select(n => n.ToString()).ToList());
            }, () => Task.FromResult(revision == 17), default));
        Assert.Equal(1, fetched);
    }

    [Trait("Category", "Integration"), Trait("Suite", "Optional")]
    [IntegrationFact("COVERAGE_REPORT", null)]
    public async Task LocalFirestoreOnly()
    {
        var output = Environment.GetEnvironmentVariable("COVERAGE_REPORT");
        Assert.False(string.IsNullOrWhiteSpace(output));
        Assert.Equal("127.0.0.1:18581", Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST"));
        var db = new FirestoreDbBuilder
        {
            ProjectId = "demo-cnt-coverage",
            EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOnly
        }.Build();
        var repo = new FirestorePortfolioRepository(db, () => 7);
        var user = db.Collection("users").Document();
        var uid = user.Id;
        var ledger = user.Collection("transactions");
        var rows = new List<object>();
        int previous = 0;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var size in new[] { 0, 149, 150, 151, 249, 250, 251, 499, 500, 501, 4999, 5000, 5001, 20000 })
        {
            foreach (var chunk in Enumerable.Range(previous, size - previous).Chunk(400))
            {
                var batch = db.StartBatch();
                foreach (var n in chunk)
                {
                    int price = n == 0 ? 1000 : 10;
                    batch.Create(ledger.Document(n == 0 ? "zz-oldest" : $"a{n:D6}"), new
                    {
                        ownerId = uid,
                        date = n == 0 ? "2025-01-01" : "2025-01-02",
                        type = "Compra",
                        ticker = "TEST3",
                        assetClass = "Ações BR",
                        quantity = 1,
                        unitPrice = price,
                        totalBrl = price
                    });
                }
                await batch.CommitAsync();
            }
            previous = size;
            var start = Stopwatch.GetTimestamp();
            var snapshot = await new GetPortfolioUseCase(repo).ExecuteAsync(uid, default);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, options).Length;
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(size, snapshot.Transactions.Select(t => t.Id).Distinct().Count());
            var expected = size == 0 ? 0 : 1000 + (size - 1) * 10;
            Assert.Equal(expected, snapshot.Transactions.Sum(t => t.TotalBrl));
            var capped = snapshot.Transactions.Take(5000).Sum(t => t.TotalBrl);
            Assert.Equal(expected, snapshot.ConsolidatedSummary?.TotalInvestedBrl ?? 0);
            Assert.Equal(size, snapshot.Assets.Sum(a => a.Quantity));
            rows.Add(new
            {
                size,
                expected,
                capped,
                bytes,
                ms,
                pages = size / 250 + 1,
                invested = snapshot.ConsolidatedSummary?.TotalInvestedBrl ?? 0,
                quantity = snapshot.Assets.Sum(a => a.Quantity),
                revisionChecks = size / 250,
                mapped = snapshot.Transactions.Count,
                rejected = snapshot.Coverage!.Rejected,
                revision = snapshot.Coverage.Revision,
                status = snapshot.Coverage.Status
            });
            if (size != 5001) continue;

            var state = user.Collection("consolidated").Document("revision");
            await state.SetAsync(new { ownerId = uid, revision = 17 });
            var invalid = ledger.Document("a000001");
            await invalid.UpdateAsync("date", "");
            var error = await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ReadCompleteAsync(uid, default));
            Assert.Contains("1 documento(s) inválido(s) em 5001", error.Message);
            Assert.Equal(17, (await state.GetSnapshotAsync()).GetValue<long>("revision"));
            await invalid.UpdateAsync("date", "2025-01-02");
            await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
            var basis = await repo.ReadCompleteAsync(uid, default);
            Assert.Equal(18, basis.Coverage!.ProjectionRevision);
            Assert.Equal(expected, basis.ConsolidatedSummary!.TotalInvestedBrl);
            Assert.Equal(size, basis.Assets.Single().Quantity);

            await new DeleteTransactionUseCase(repo, repo, repo).ExecuteAsync(uid, "a000001", default);
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ResetPortfolioCollectionsAsync(basis, default));
            var after = await repo.ReadCompleteAsync(uid, default);
            Assert.Equal(19, after.Coverage!.ProjectionRevision);
            Assert.Equal(expected - 10, after.ConsolidatedSummary!.TotalInvestedBrl);
            await invalid.SetAsync(new
            {
                ownerId = uid,
                date = "2025-01-02",
                type = "Compra",
                ticker = "TEST3",
                assetClass = "Ações BR",
                quantity = 1,
                unitPrice = 10,
                totalBrl = 10
            });
            await Assert.ThrowsAsync<PortfolioConflictException>(() => new GetPortfolioUseCase(repo).ExecuteAsync(uid, default));
            await Assert.ThrowsAsync<PortfolioConflictException>(() => repo.ResetPortfolioCollectionsAsync(after, default));
            await new ReconcilePortfolioUseCase(repo, repo, repo).ExecuteAsync(uid, default);
            var preview = (await repo.ReadCompleteAsync(uid, default)).Coverage!;
            var reset = await new ResetPortfolioUseCase(repo, repo).ExecuteAsync(uid, new("ZERAR"), default, preview.ResetPreview, preview.Revision);
            Assert.Equal(size, reset.Data!.Backup.Transactions.Count);
            var empty = await new GetPortfolioUseCase(repo).ExecuteAsync(uid, default);
            Assert.Equal("empty", empty.Coverage!.Status);
            Assert.Equal(21, empty.Coverage.Revision);
            Assert.Empty(empty.Transactions);
            user = db.Collection("users").Document();
            uid = user.Id;
            ledger = user.Collection("transactions");
            previous = 0;
        }
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
    }
}
