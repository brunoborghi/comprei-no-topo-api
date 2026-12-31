using System.Globalization;

namespace CompreiNoTopo.Application.UseCases.Market;

/// The share of the rent a fund does not receive, as its manager reports it. Another quantity than vacancyPct, which is
/// weighed by the area. No source collects it: someone reads the report and declares the number, and it lasts a few months.
public sealed record FinancialVacancy(double ValuePct, string ReferenceMonth, string ValidUntil, string Source, string Document)
{
    public const string ManagerReport = "manager_report";
    public const int LifeMonths = 3;

    /// Null when something is missing, before the month it speaks of and after the last day of the third month that follows it.
    public static FinancialVacancy? Of(double? valuePct, string? month, string? document, DateOnly today)
    {
        if (valuePct is not (>= 0 and <= 100) || string.IsNullOrWhiteSpace(document) ||
            !DateOnly.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) return null;
        var until = start.AddMonths(LifeMonths + 1).AddDays(-1);
        return today < start || today > until ? null
            : new(valuePct.Value, month, until.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ManagerReport, document);
    }
}
