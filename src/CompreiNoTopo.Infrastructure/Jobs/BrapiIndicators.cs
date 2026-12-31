using System.Text.RegularExpressions;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Infrastructure.Market.Brapi;

namespace CompreiNoTopo.Infrastructure.Jobs;

/// One instrument of a screener, in the units of the API. The same row goes to the store.
internal sealed record BrapiIndicatorRow(FundamentusRow Values, string? Name = null, string? Cnpj = null);

/// What the screeners do not have and is asked by ticker, only for what is in a portfolio.
/// CnpjAt is when the company was asked, with or without an answer about it. It is asked less often than the rest.
internal sealed record BrapiComplement(DateTimeOffset CollectedAt, double? RoicPct, double? VacancyPct, string? Cnpj = null, DateTimeOffset? CnpjAt = null);

internal static partial class BrapiIndicators
{
    [GeneratedRegex("^[A-Z0-9]{4}[0-9]{1,2}$")]
    private static partial Regex Ticker();

    /// The provider gives returns, yields and vacancy as fractions of one.
    public static double? Pct(double? fraction) => fraction is double f ? Number(f * 100) : null;

    private static double? Number(double? value) => value is double v && double.IsFinite(v) ? Math.Round(v, 4) : null;

    public static (string Ticker, BrapiIndicatorRow Row)? Row(BrapiScreenedStock item) =>
        item is not { SubType: null or "stock" or "unit", Metrics: { } m } ? null : Kept(item.Symbol, item.Name, null,
            new(Number(m.TrailingPE), Number(m.PriceToBook), Pct(m.ReturnOnEquity), Pct(m.DividendYield), Number(m.EnterpriseToEbitda),
                null, null, null, Number(m.EarningsPerShare), Number(m.BookValuePerShare)));

    public static (string Ticker, BrapiIndicatorRow Row)? Row(BrapiScreenedFund item) =>
        item is not { SubType: null or "fii", Metrics: { } m } ? null : Kept(item.Symbol, item.Name, item.Fund?.Cnpj,
            new(null, Number(m.PriceToNav), null, Pct(m.DividendYield), null, null, null, null, null, Number(m.NavPerShare)));

    private static (string, BrapiIndicatorRow)? Kept(string symbol, string? name, string? cnpj, FundamentusRow values)
    {
        var ticker = BrapiSymbols.Canonical(symbol);
        return Ticker().IsMatch(ticker) && values != new FundamentusRow(null, null, null, null, null, null, null, null)
            ? (ticker, new(values, name, Cnpj(cnpj))) : null;
    }

    /// The company of a share, as the own calculation writes it. A number that does not close is absent.
    public static string? Issuer(string? raw) => Cnpj(raw) is { } cnpj && IssuerIdentity.Valid(cnpj) ? cnpj : null;

    private static string? Cnpj(string? raw)
    {
        var digits = string.Concat((raw ?? "").Where(char.IsAsciiDigit));
        return digits.Length == 14 ? $"{digits[..2]}.{digits[2..5]}.{digits[5..8]}/{digits[8..12]}-{digits[12..]}" : null;
    }
}
