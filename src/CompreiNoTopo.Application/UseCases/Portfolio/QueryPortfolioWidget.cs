using System.Globalization;
using CompreiNoTopo.Application.Abstractions;
using CompreiNoTopo.Application.DTOs;
using CompreiNoTopo.Application.UseCases.Market;
using CompreiNoTopo.Domain.Entities;
using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.UseCases.Portfolio;

public sealed class QueryPortfolioWidget(GetPortfolioUseCase portfolio, QueryPortfolioOverview overview,
    QueryMarketQuotes quotes, ITradingCalendar calendar, IStreetModeReader street, TimeProvider clock)
{
    private const string Dollar = "USDBRL=X";
    private const int SeriesDays = 30;

    public async Task<PortfolioWidgetAnswer> ExecuteAsync(string owner, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // Before the portfolio, which is read only with the mode off. In doubt it is an outage and not a lock: the widget keeps a lock
        // until the app is opened.
        if (await street.IsOnAsync(owner, ct) is not { } locked) throw new FirestoreUnavailableException("Modo rua temporariamente indisponível.");
        if (locked) return new PortfolioWidgetLock(true, Instant(now));
        var today = TradingSessions.DayOf(now);
        var sessions = await calendar.ReadAsync(today, ct);
        var latest = sessions.Latest(now);
        var book = await portfolio.ExecuteAsync(owner, ct, useProjection: true);
        // The week can start before the days of the line.
        var daily = await overview.WealthDailyAsync(owner, Iso(latest.Date.AddDays(-SeriesDays - 10)), Iso(today), ct);
        var series = (daily?.Days ?? []).Select(d => new WealthDay(Day(d.Date), (decimal)d.BalanceBrl, (decimal)d.NetFlowBrl, d.Estimated, d.Adjusted)).ToList();

        var (prices, trades) = await PricesAsync(book, latest.Date, ct);
        var dollar = prices.GetValueOrDefault(Dollar);
        // In the first minutes the prices still come from the session before.
        var session = latest;
        var move = PortfolioMove.On(session.Date, book.Assets, book.Transactions, prices, dollar);
        if (move == null && PortfolioMove.On(sessions.Before(session.Date).Date, book.Assets, book.Transactions, prices, dollar) is { } earlier)
            (move, session) = (earlier, sessions.Before(session.Date));

        var stored = book.Assets.Sum(a => (decimal)a.BalanceBrl);
        var current = move?.BalanceBrl ?? stored;
        var summary = book.ConsolidatedSummary;
        var income = Income(summary?.DividendsSummary, today, sessions.After(today).Date);
        var weekStart = sessions.Before(session.Date.AddDays(-(((int)session.Date.DayOfWeek + 6) % 7))).Date;
        var period = daily?.Through is { } end && series.Count > 0 && series[^1].Date == Day(end)
            ? PeriodMove.Since(weekStart, series, summary?.Returns?.DailyTwr?.ClosingAdjustmentsBrl?.Values.Sum() ?? 0, stored, current) : null;
        var week = period == null ? null : new WidgetWeek(Iso(period.From), Pct(period.Pct), (double)period.Brl,
            Money(Payments(summary?.DividendsSummary).Where(e => e.Date.CompareTo(Iso(weekStart)) > 0 && e.Date.CompareTo(Iso(today)) <= 0).Sum(e => e.NetTotalBrl)));
        var wealth = Wealth(series, summary?.WealthPeak, session.Date, current, move != null);
        var movers = Movers(move);

        var open = sessions.On(today) is { } hours && now >= hours.Open && now < hours.Close;
        var next = sessions.On(today) is { } own && now < own.Close ? now < own.Open ? own.Open : own.Close : sessions.After(today).Open;
        var asOf = move == null ? null : trades.Where(t => t.Key != Dollar && t.Value <= now).Max(t => (DateTimeOffset?)t.Value);
        return new PortfolioWidgetView(false, Instant(asOf ?? book.Coverage?.LastProjectionAt ?? now), book.Coverage?.Revision ?? 0,
            new(open ? "open" : sessions.On(today) == null ? "holiday" : "closed", Iso(latest.Date), Instant(next)),
            move == null ? null : new(Iso(move.Date), Pct(move.Pct), (double)move.Brl, Iso(sessions.Before(move.Date).Date), move.Partial),
            week, wealth, movers, income, Cards(sessions, today, session.Date, income, movers, week, wealth));
    }

    private async Task<(Dictionary<string, MarketPrice>, Dictionary<string, DateTimeOffset>)> PricesAsync(
        PortfolioSnapshot book, DateOnly day, CancellationToken ct)
    {
        var prices = new Dictionary<string, MarketPrice>(StringComparer.Ordinal);
        var trades = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var tickers = PortfolioMove.Tickers(book.Assets, book.Transactions, day);
        if (tickers.Count == 0) return (prices, trades);
        var asked = book.Assets.Any(a => PortfolioMove.Listed(a.AssetClass) && (a.Currency == "USD" || a.AssetClass == "Cripto"))
            ? tickers.Append(Dollar) : tickers;
        MarketQuotesPage page;
        try
        {
            page = await quotes.ExecuteAsync([.. asked], ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (prices, trades);
        }
        foreach (var (key, quote) in page.Quotes)
        {
            var ticker = key.Trim().ToUpperInvariant();
            var trade = At(quote.Clock?.TradedAt);
            prices[ticker] = new(quote.Price, quote.Clock?.PreviousClose, quote.Currency, Local(trade), Local(At(quote.Clock?.CollectedAt ?? quote.UpdatedAt)));
            if (trade is { } instant) trades[ticker] = instant;
        }
        return (prices, trades);

        static DateOnly? Local(DateTimeOffset? instant) => instant is { } at ? TradingSessions.DayOf(at) : null;
        static DateTimeOffset? At(string? text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
    }

    private static WidgetWealth? Wealth(List<WealthDay> series, WealthPeak? stored, DateOnly day, decimal current, bool live)
    {
        if (current <= 0) return null;
        var points = series.Where(d => d.Date > day.AddDays(-SeriesDays) && (!live || d.Date < day))
            .Select(d => new WidgetPoint(Iso(d.Date), Money((double)d.BalanceBrl), d.Estimated)).ToList();
        if (live) points.Add(new(Iso(day), Money((double)current), false));
        var beaten = live && stored is { BalanceBrl: > 0 } && (double)current > stored.BalanceBrl;
        var peak = beaten ? new WidgetPeak(Iso(day), Money((double)current)) : stored == null ? null : new(stored.Date, Money(stored.BalanceBrl));
        return new(Money((double)current), points, peak, peak is { Brl: > 0 } ? Pct(((double)current / (beaten ? (double)current : stored!.BalanceBrl) - 1) * 100) : null,
            beaten || peak?.Date == Iso(day));
    }

    private static WidgetMovers? Movers(PortfolioMove? move)
    {
        var held = move?.Assets.Where(a => a.BalanceBrl > 0 && Pct(a.Pct) != 0).ToList();
        if (held is not { Count: > 0 }) return null;
        static WidgetMove View(AssetMove a) => new(a.Ticker, Pct(a.Pct));
        var up = held.Where(a => a.Pct > 0).OrderByDescending(a => a.Pct).ThenByDescending(a => a.BalanceBrl).FirstOrDefault();
        var down = held.Where(a => a.Pct < 0).OrderBy(a => a.Pct).ThenByDescending(a => a.BalanceBrl).FirstOrDefault();
        return new(up == null ? null : View(up), down == null ? null : View(down),
            [.. held.OrderByDescending(a => Math.Abs(a.Pct)).ThenByDescending(a => a.BalanceBrl).Take(3).Select(View)]);
    }

    private static IEnumerable<ConsolidatedDividendEntry> Payments(DividendsConsolidatedSummary? income) =>
        (income?.Entries ?? []).Where(e => e.Status is "Pago" or "A Receber");

    private static WidgetIncome Income(DividendsConsolidatedSummary? income, DateOnly today, DateOnly until)
    {
        string first = Iso(today), last = Iso(until);
        bool Near(string? date) => date != null && string.CompareOrdinal(date, first) >= 0 && string.CompareOrdinal(date, last) <= 0;
        var next = Payments(income).Where(e => e.Status == "A Receber" && string.CompareOrdinal(e.Date, first) >= 0)
            .OrderBy(e => e.Date, StringComparer.Ordinal).ThenByDescending(e => e.NetTotalBrl).FirstOrDefault();
        var agenda = Payments(income).Where(e => Near(e.Date)).Select(e => new WidgetEvent(e.Ticker, "payment", e.Date, Money(e.NetTotalBrl)))
            .Concat((income?.IncomeBook?.Rights ?? []).Where(r => Near(r.RecordDate)).Select(r =>
                new WidgetEvent(r.Ticker, "record", r.RecordDate, r.NetBrl is { } net ? Money(net) : null)))
            .OrderBy(e => e.Date, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal).ThenByDescending(e => e.NetBrl)
            .Take(20).ToList();
        return new(income?.UpcomingTotalBrl ?? 0, next == null ? null : new(next.Ticker, next.Date, Money(next.NetTotalBrl)), agenda);
    }

    // Today and tomorrow, so that the widget turns the card at midnight without the network.
    private static List<WidgetCard> Cards(TradingSessions sessions, DateOnly today, DateOnly moved, WidgetIncome income,
        WidgetMovers? movers, WidgetWeek? week, WidgetWealth? wealth)
    {
        var cards = new List<WidgetCard>();
        foreach (var day in new[] { today, today.AddDays(1) })
        {
            DateTimeOffset start = TradingSessions.At(day), end = TradingSessions.At(day.AddDays(1));
            void Card(string id, DateTimeOffset from, DateTimeOffset to, int priority) => cards.Add(new(id, Instant(from), Instant(to), priority));
            if (income.UpcomingTotalBrl > 0) Card("income", start, end, 5);
            if (sessions.On(day) is not { } session)
            {
                if (week != null) Card("week", start, end, 10);
                if (movers != null && day == today) Card("movers", start, end, 1);
                continue;
            }
            if (income.Agenda.Any(e => e.Date == Iso(day))) Card("agenda", start, session.Open, 10);
            if (day != today) continue;
            if (movers != null)
            {
                Card("movers", start, session.Open, 1);
                Card("movers", session.Open, session.Close, 10);
                Card("movers", session.Close, end, 1);
            }
            if (wealth is { IsNewPeak: true } && moved == day) Card("peak", session.Close, session.Close.AddHours(2), 20);
        }
        return cards;
    }

    private static DateOnly Day(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Instant(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    private static double Money(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
    private static double Pct(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
