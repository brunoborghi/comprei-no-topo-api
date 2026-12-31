namespace CompreiNoTopo.Application.DTOs;

/// The monthly closes of the official file against the ones of brapi. Only the differences above the threshold are listed.
public sealed record ClosesComparison(double ThresholdPct, IReadOnlyList<ComparedCloses> Tickers);

/// Since is when brapi was first stored for the ticker. Months counts the ones that both have, from From to Through.
public sealed record ComparedCloses(string Ticker, string Since, int Months, string? From, string? Through, IReadOnlyList<CloseDifference> Differences);

/// Both in reais for one share, as traded. DiffPct is how far brapi is from the official file.
public sealed record CloseDifference(string Month, double Cotahist, double Brapi, double DiffPct);
