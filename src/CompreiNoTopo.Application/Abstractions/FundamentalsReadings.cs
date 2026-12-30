using CompreiNoTopo.Application.DTOs;

namespace CompreiNoTopo.Application.Abstractions;

// None of these throws because the source did not answer: the reading comes with the reason.

public interface IFinancialStatementsReader
{
    Task<SourceReading<CvmFinancialsPayload>> ReadAsync(string ticker, StatementPeriod period, CancellationToken ct);
}

public interface IRealEstateFundReader
{
    Task<SourceReading<FiiReading>> ReadAsync(string ticker, CancellationToken ct);
}

public interface IScreenerReader
{
    Task<SourceReading<ScreenerReading>> ReadAsync(ScreenerQuery query, CancellationToken ct);
}

public interface IFundHoldingsReader
{
    /// Only the code of the fund leaves. Null when its composition is not known.
    Task<FundComposition?> ReadAsync(string symbol, CancellationToken ct);
}

public interface IPortfolioExposure
{
    /// Throws, as every reading of the portfolio, when the portfolio itself cannot be read.
    Task<SourceReading<ExposureReading>> ExecuteAsync(string uid, CancellationToken ct);
}

public interface IFundamentalsComparisonReader
{
    Task<SourceReading<FundamentalsComparison>> ReadAsync(CancellationToken ct);
}
