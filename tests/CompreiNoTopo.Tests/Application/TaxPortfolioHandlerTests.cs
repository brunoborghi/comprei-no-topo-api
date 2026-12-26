using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.UseCases.Portfolio;
using CompreiNoTopo.Domain.Entities;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class TaxPortfolioHandlerTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2027, 1, 1, 1, 0, 0, TimeSpan.Zero);
    }

    private sealed class FiscalStore : ITaxInputsStore
    {
        public int Reads;
        public int Writes;

        public Task<TaxInputs> ReadTaxInputsAsync(string uid, long epoch, CancellationToken ct)
        {
            Assert.Equal("owner", uid);
            Assert.Equal(12, epoch);
            Reads++;
            return Task.FromResult(TaxInputs.Empty);
        }

        public Task SaveTaxInputsAsync(string uid, PortfolioCoverage coverage, TaxInputs inputs, CancellationToken ct)
        {
            Assert.Equal("owner", uid);
            Assert.Equal(12, coverage.ImportEpoch);
            Assert.Equal(17, coverage.Revision);
            Assert.Equal("token", coverage.ReadToken);
            Assert.Equal(0, inputs.Version);
            Writes++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task TaxHandlerChecksCurrentPortfolioAndPreservesEpochAndInputVersion()
    {
        var book = new PortfolioUseCasesTests.FakePortfolioRepository();
        var taxes = new FiscalStore();
        var handler = new TaxPortfolioHandler(book, taxes, new Clock());
        var coverage = new PortfolioCoverage(17, 17, 0, 0, 0, true, "current") { ImportEpoch = 12, ReadToken = "token" };
        book.CoverageOverride = coverage with { Status = "pending" };
        await Assert.ThrowsAsync<PortfolioConflictException>(() => handler.ReadAsync("owner", 2025, null, default));
        Assert.Equal(0, taxes.Reads);
        book.CoverageOverride = coverage;
        Assert.Null(await handler.ReadAsync("owner", 2027, null, default));
        var report = await handler.ReadAsync("owner", null, null, default);
        Assert.Equal(2025, report!.Year);
        Assert.Equal(new DateOnly(2025, 12, 31), report.AsOf);
        Assert.NotNull(report.ReconciliationTemplate);
        var current = await handler.ReadAsync("owner", 2026, null, default);
        Assert.Equal(new DateOnly(2026, 12, 31), current!.AsOf);
        Assert.Equal(2, taxes.Reads);
        await Assert.ThrowsAsync<PortfolioConflictException>(() =>
            handler.SaveAsync("owner", new(2025, 16, TaxInputs.Empty), null, default));
        Assert.Equal(0, taxes.Writes);
        var saved = await handler.SaveAsync("owner", new(2025, 17, TaxInputs.Empty), "off", default);
        Assert.Equal(1, taxes.Writes);
        Assert.Equal(1, saved!.Assessment!.Inputs.Version);
        Assert.Null(saved.ReconciliationTemplate);
    }
}
