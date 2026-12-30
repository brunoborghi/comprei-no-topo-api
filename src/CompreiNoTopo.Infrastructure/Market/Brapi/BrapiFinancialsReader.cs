using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Infrastructure.Market.Brapi;

/// The statements of a company. Not filled yet: it asks nobody.
public sealed class BrapiFinancialsReader : IFinancialStatementsReader
{
    public Task<SourceReading<CvmFinancialsPayload>> ReadAsync(string ticker, StatementPeriod period, CancellationToken ct) =>
        Task.FromResult(new SourceReading<CvmFinancialsPayload>(ReadingReasons.NotAvailable));
}
