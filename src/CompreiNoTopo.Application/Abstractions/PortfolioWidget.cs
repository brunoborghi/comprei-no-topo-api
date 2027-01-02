using CompreiNoTopo.Domain.Services;

namespace CompreiNoTopo.Application.Abstractions;

public interface ITradingCalendar
{
    /// <summary>The sessions around one day. A calendar that cannot be read falls back, and never fails the caller.</summary>
    Task<TradingSessions> ReadAsync(DateOnly around, CancellationToken ct);
}

/// <summary>Either the portfolio or, with the street mode on, only that it is locked.</summary>
public abstract record PortfolioWidgetAnswer;

/// <summary>AsOf is when it was answered.</summary>
public sealed record PortfolioWidgetLock(bool Locked, string AsOf) : PortfolioWidgetAnswer;

/// <summary>What the home screen widget shows. Locked is always false here. Session is open, closed or holiday, and a card is agenda, movers, income, week or peak.</summary>
public sealed record PortfolioWidgetView(bool Locked, string AsOf, long Revision, WidgetSession Session, WidgetDay? Day, WidgetWeek? Week,
    WidgetWealth? Wealth, WidgetMovers? Movers, WidgetIncome Income, IReadOnlyList<WidgetCard> Cards) : PortfolioWidgetAnswer;

/// <summary>TradingDate is the last session that has started.</summary>
public sealed record WidgetSession(string State, string TradingDate, string NextChangeAt);

/// <summary>Date is the session of the move, and BasisDate the one it is measured from.</summary>
public sealed record WidgetDay(string Date, double Pct, double Brl, string BasisDate, bool Partial);

/// <summary>From is the close the week is measured from. IncomeBrl is what was paid since.</summary>
public sealed record WidgetWeek(string From, double Pct, double Brl, double IncomeBrl);

public sealed record WidgetWealth(double BalanceBrl, IReadOnlyList<WidgetPoint> Series, WidgetPeak? Peak, double? FromPeakPct, bool IsNewPeak);

public sealed record WidgetPoint(string Date, double Brl, bool Estimated);

public sealed record WidgetPeak(string Date, double Brl);

public sealed record WidgetMovers(WidgetMove? Up, WidgetMove? Down, IReadOnlyList<WidgetMove> Top);

public sealed record WidgetMove(string Ticker, double Pct);

/// <summary>Agenda has the days until the next session, each with its date.</summary>
public sealed record WidgetIncome(double UpcomingTotalBrl, WidgetPayment? Next, IReadOnlyList<WidgetEvent> Agenda);

public sealed record WidgetPayment(string Ticker, string Date, double NetBrl);

/// <summary>Kind is payment or record. NetBrl is null when the value in reais is not known.</summary>
public sealed record WidgetEvent(string Ticker, string Kind, string Date, double? NetBrl);

/// <summary>The clock of the device picks the card with the highest priority among the ones in their window. To is exclusive.</summary>
public sealed record WidgetCard(string Id, string From, string To, int Priority);
