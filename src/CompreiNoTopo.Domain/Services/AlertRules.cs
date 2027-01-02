using System.Globalization;

namespace CompreiNoTopo.Domain.Services;

/// <summary>When an alert fires and what its notice says. Only public market data: never a balance, a quantity or a result.</summary>
public static class AlertRules
{
    public const string Income = "dividend_announced";
    public const string LimitKind = "alert_limit";
    /// <summary>How many active alerts of one owner are evaluated.</summary>
    public const int MaxActive = 50;

    // A source may date an event by another day near it, and round its amount.
    private const int SameEventDays = 5;
    private const double SameEventTolerance = 0.02;

    private static readonly NumberFormatInfo Brazilian = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = "." };

    public static bool OnPrice(string rule) => rule is "above_price" or "below_price" or "below_bazin" or "below_graham" or "pvp_below" || OncePerSession(rule);

    /// <summary>These stay active. The others rest until the owner arms them again.</summary>
    public static bool OncePerSession(string rule) => rule is "day_up_pct" or "day_down_pct";

    /// <summary>The value compared with the target, when the rule fires. What is absent never fires.</summary>
    public static double? Fired(string rule, double target, double price, double? dayChangePct, double? bookValue)
    {
        if (!(target > 0) || !double.IsFinite(target) || !(price > 0) || !double.IsFinite(price)) return null;
        double? compared = rule switch
        {
            "above_price" or "below_price" or "below_bazin" or "below_graham" => price,
            "day_up_pct" or "day_down_pct" => dayChangePct,
            "pvp_below" => bookValue > 0 ? price / bookValue : null,
            _ => null
        };
        if (compared is not { } value || !double.IsFinite(value)) return null;
        var fires = rule switch
        {
            "above_price" or "day_up_pct" => value >= target,
            "day_down_pct" => value <= -target,
            _ => value <= target
        };
        return fires ? Math.Round(value, 4) : null;
    }

    public static string Title(string rule, string ticker, double target, string currency) => rule switch
    {
        "above_price" => $"{ticker} acima de {Money(target, currency)}",
        "below_price" => $"{ticker} abaixo de {Money(target, currency)}",
        "below_bazin" => $"{ticker} abaixo do preço-teto de Bazin, {Money(target, currency)}",
        "below_graham" => $"{ticker} abaixo do valor de Graham, {Money(target, currency)}",
        "day_up_pct" => $"{ticker} em alta de mais de {Number(target, "0.##")}% no dia",
        "day_down_pct" => $"{ticker} em queda de mais de {Number(target, "0.##")}% no dia",
        "pvp_below" => $"{ticker} com P/VP abaixo de {Number(target, "0.00##")}",
        _ => ticker
    };

    /// <summary>Delayed says that the quote is of B3, which comes fifteen minutes later.</summary>
    public static string Body(string rule, double value, double price, string currency, DateTimeOffset tradedAt, bool delayed)
    {
        var day = TradingSessions.DayOf(tradedAt);
        var time = TimeOnly.FromTimeSpan(tradedAt - TradingSessions.At(day)).ToString("HH:mm", CultureInfo.InvariantCulture);
        var at = $"{Money(price, currency)} às {time}.";
        var text = OncePerSession(rule) ? $"{Number(value, "0.00")}% no dia, {at}" : rule == "pvp_below" ? $"P/VP de {Number(value, "0.00##")}, com {at}" : at;
        return delayed ? text + " Cotação com 15 min de atraso." : text;
    }

    public static string IncomeTitle(string ticker, string kind, bool fund) => $"{ticker} anunciou {IncomeName(kind, fund)}";

    /// <summary>Deadline says that the date is the last day the payment may be made.</summary>
    public static string IncomeBody(string ticker, string kind, bool fund, double amount, string currency, DateOnly announced, DateOnly? payment, bool deadline)
    {
        var text = $"{IncomeTitle(ticker, kind, fund)} de {Money(amount, currency)} por {(fund ? "cota" : "ação")}";
        return payment is not { } day ? text + ". A data de pagamento ainda não foi informada."
            : $"{text}, pagamento {(deadline ? "até" : "em")} {day.ToString(day.Year == announced.Year ? "dd'/'MM" : "dd'/'MM'/'yyyy", CultureInfo.InvariantCulture)}.";
    }

    /// <summary>What a locked screen may show when the owner has the street mode on. It names no asset and no value.</summary>
    public static (string Title, string Body) Discreet(string rule) =>
        (rule == Income ? "Há provento novo" : "Um alerta seu disparou", "Abra o app para ver.");

    private static string IncomeName(string kind, bool fund) => kind switch { "jcp" => "JCP", "amortization" => "amortização", _ => fund ? "rendimento" : "dividendo" };

    /// <summary>What is remembered of an event already told.</summary>
    public static string IncomeKey(string kind, DateOnly day, double amount) =>
        FormattableString.Invariant($"{kind}|{day:yyyy-MM-dd}|{amount:0.######}");

    /// <summary>True when one of the keys is of the same event, even if another source wrote it.</summary>
    public static bool Known(IEnumerable<string> keys, string kind, DateOnly day, double amount) => keys.Any(key =>
        key.Split('|') is [var known, var date, var value] && known == kind &&
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var told) &&
        Math.Abs(told.DayNumber - day.DayNumber) <= SameEventDays &&
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var paid) && Math.Abs(paid - amount) <= SameEventTolerance * Math.Abs(paid));

    private static string Money(double value, string currency) =>
        (currency switch { "BRL" => "R$ ", "USD" => "US$ ", _ => currency + " " }) + Number(value, "#,##0.00######");

    private static string Number(double value, string format) => value.ToString(format, Brazilian);
}
