using System.Globalization;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Enums;

namespace CompreiNoTopo.Domain.Services;

/// <summary>A price with the close before it. The days are in Brasília.</summary>
public sealed record MarketPrice(double Price, double? PreviousClose, string Currency, DateOnly? TradedOn, DateOnly? CollectedOn);

public sealed record AssetMove(string Ticker, double Pct, decimal BalanceBrl);

/// <summary>
/// How much the portfolio moved in one session, position by position, from the close before it. The stored series
/// is not the base: it only advances when the book is recalculated, and would add up the days in between.
/// </summary>
public sealed record PortfolioMove(DateOnly Date, double Pct, decimal Brl, bool Partial, decimal BalanceBrl,
    IReadOnlyList<AssetMove> Assets)
{
    public static bool Listed(string assetClass) => PortfolioConstants.NormalizeAssetClass(assetClass) is not
        ("Renda Fixa" or "Tesouro" or "Previdência / Outros");

    /// <summary>The listed tickers whose price the move needs, with the ones sold out on the day.</summary>
    public static IReadOnlyList<string> Tickers(IEnumerable<PortfolioAsset> assets, IEnumerable<PortfolioTransaction> trades, DateOnly day) =>
        [.. assets.Where(a => Listed(a.AssetClass)).Select(a => Key(a.Ticker))
            .Concat(Of(trades, day).Where(t => Listed(t.AssetClass)).Select(t => Key(t.Ticker!)))
            .Distinct(StringComparer.Ordinal)];

    /// <summary>Null when no position has a price of the day.</summary>
    public static PortfolioMove? On(DateOnly day, IReadOnlyCollection<PortfolioAsset> assets,
        IEnumerable<PortfolioTransaction> transactions, IReadOnlyDictionary<string, MarketPrice> prices, MarketPrice? dollar)
    {
        var trades = Of(transactions, day).ToLookup(t => Key(t.Ticker!), StringComparer.Ordinal);
        var held = assets.GroupBy(a => Key(a.Ticker), StringComparer.Ordinal).Select(g => (Ticker: g.Key,
            g.First().AssetClass, g.First().Currency, Units: g.Sum(a => (decimal)a.Quantity), Stored: g.Sum(a => (decimal)a.BalanceBrl))).ToList();
        var known = held.Select(h => h.Ticker).ToHashSet(StringComparer.Ordinal);
        held.AddRange(trades.Where(g => !known.Contains(g.Key)).Select(g => (g.Key, g.First().AssetClass, g.First().Currency, 0m, 0m)));

        decimal gain = 0, basis = 0, balance = 0;
        var partial = false;
        var moves = new List<AssetMove>();
        foreach (var (ticker, assetClass, currency, units, stored) in held)
        {
            // Kept at the stored balance, with no move of its own.
            void Still(bool missing)
            {
                basis += stored;
                balance += stored;
                partial |= missing;
            }

            if (!Listed(assetClass)) { Still(false); continue; }
            var own = trades[ticker].ToList();
            // A conversion or a split changes the units and the scale of the close before it.
            if (own.Any(t => t.Group == "Conversão" || !Buys(t) && !Sells(t) && t.EventFactor != null)) { Still(true); continue; }
            var foreign = prices.GetValueOrDefault(ticker)?.Currency == "USD";
            if (!prices.TryGetValue(ticker, out var quote) || quote.Price <= 0 || foreign && dollar is not { Price: > 0 } ||
                (foreign ? currency != "USD" && PortfolioConstants.NormalizeAssetClass(assetClass) != "Cripto" : currency != "BRL"))
            { Still(true); continue; }

            var fx = foreign ? (decimal)dollar!.Price : 1;
            var fxBefore = foreign ? (decimal)Before(dollar!, day) : 1;
            decimal bought = 0, sold = 0, paid = 0, received = 0;
            foreach (var t in own)
            {
                var amount = Math.Abs((decimal)t.TotalBrl) * (t.Currency == "USD" ? fx : 1);
                var fee = Math.Abs((decimal)t.FeesBrl);
                var quantity = Math.Abs((decimal)(t.Quantity ?? 0));
                if (Buys(t)) { bought += quantity; paid += amount + fee; }
                else if (Sells(t)) { sold += quantity; received += amount - fee; }
            }
            var opening = units - bought + sold;
            if (opening < 0) { Still(true); continue; }

            var price = (decimal)quote.Price;
            var before = (decimal)Before(quote, day);
            var value = units * price * fx;
            var start = opening * before * fxBefore;
            gain += value + received - start - paid;
            basis += start + paid;
            balance += value;
            if (quote.TradedOn >= day && quote.PreviousClose is > 0)
                moves.Add(new(ticker, (double)(price / before - 1) * 100, value));
            // The source was asked on the day and there was no trade: the price did not move. Otherwise it is not known.
            else partial |= quote.TradedOn >= day || !(quote.CollectedOn >= day);
        }
        return moves.Count == 0 || basis <= 0 ? null
            : new(day, (double)(gain / basis) * 100, decimal.Round(gain, 2), partial, decimal.Round(balance, 2), moves);
    }

    private static double Before(MarketPrice quote, DateOnly day) =>
        quote.TradedOn >= day && quote.PreviousClose is > 0 and var close ? close : quote.Price;

    private static IEnumerable<PortfolioTransaction> Of(IEnumerable<PortfolioTransaction> rows, DateOnly day)
    {
        var iso = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return rows.Where(t => !string.IsNullOrWhiteSpace(t.Ticker) && t.Date.StartsWith(iso, StringComparison.Ordinal) &&
            t.Status is not ("Cancelado" or "Cancelada" or "A Receber") && (Buys(t) || Sells(t) || t.EventFactor != null));
    }

    private static bool Buys(PortfolioTransaction t) => t.Type is "Compra" or "Aporte";
    private static bool Sells(PortfolioTransaction t) => t.Type is "Venda" or "Retirada";
    private static string Key(string ticker) => ticker.Trim().ToUpperInvariant();
}

/// <summary>The move since the close of one day, by the stored series up to its end and by the current prices after it.</summary>
public sealed record PeriodMove(DateOnly From, double Pct, decimal Brl)
{
    /// <param name="stored">Balance the book was published with, on the last day of the series.</param>
    /// <param name="current">The same positions at the current prices.</param>
    /// <param name="adjustment">Change of price basis on the last day of the series. It is not a gain.</param>
    public static PeriodMove? Since(DateOnly from, IReadOnlyList<WealthDay> days, decimal adjustment, decimal stored, decimal current)
    {
        var start = -1;
        for (var i = 0; i < days.Count; i++)
            if (days[i].Date == from) start = i;
        if (start < 0 || days[start].BalanceBrl <= 0 || stored <= 0) return null;
        decimal factor = 1, gain = 0, previous = days[start].BalanceBrl;
        for (var i = start + 1; i < days.Count; i++)
        {
            var close = days[i].BalanceBrl - (i == days.Count - 1 ? adjustment : 0);
            // Money that comes in shares the return of the day, as in the daily series.
            var basis = previous + Math.Max(0, days[i].NetFlowBrl);
            if (basis <= 0) return null;
            var move = close - previous - days[i].NetFlowBrl;
            gain += move;
            factor *= 1 + move / basis;
            previous = days[i].BalanceBrl;
        }
        gain += current - stored;
        factor *= current / stored;
        return new(from, (double)(factor - 1) * 100, decimal.Round(gain, 2));
    }
}
