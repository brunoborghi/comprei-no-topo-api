using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

/// The weight of the portfolio by company, sector and country. Not filled yet: it reads nothing.
public sealed class PortfolioExposure : IPortfolioExposure
{
    public Task<SourceReading<ExposureReading>> ExecuteAsync(string uid, CancellationToken ct) =>
        Task.FromResult(new SourceReading<ExposureReading>(ReadingReasons.NotAvailable));
}
