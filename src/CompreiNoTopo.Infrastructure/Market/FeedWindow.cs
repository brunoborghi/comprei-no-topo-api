using System.Collections.Concurrent;
using CompreiNoTopo.Application;
namespace CompreiNoTopo.Infrastructure.Market;

public sealed class FeedWindow
{
    public string[] Accepted { get; }
    public string[] Ignored { get; }
    public DateOnly? RequestedFrom { get; }
    public DateOnly? RequestedTo { get; }
    public DateOnly? From { get; }
    public DateOnly? To { get; }
    public ConcurrentBag<string> Success { get; } = new();
    public ConcurrentBag<string> Failed { get; } = new();
    public FeedWindow(IEnumerable<string> symbols, DateOnly? from = null, DateOnly? to = null, bool calendar = false)
    {
        var normalized = symbols.Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0)
            .Select(s => s.EndsWith(".SA", StringComparison.Ordinal) ? s[..^3] : s).Distinct().Order(StringComparer.Ordinal).ToArray();
        Accepted = normalized.Where(s => MarketProxyService.IsSafeSymbol(s) && !MarketProxyService.IsNonExchangeTicker(s)).Take(105).ToArray();
        Ignored = normalized.Except(Accepted).ToArray();
        RequestedFrom = from;
        RequestedTo = to;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        From = from ?? (calendar ? today.AddMonths(-1) : null);
        To = to ?? (calendar ? today.AddMonths(3) : null);
    }
    public async Task<List<T>> Read<T>(string source, Func<Task<List<T>>> fetch, CancellationToken ct, bool emptyUnknown = false)
    {
        try
        {
            var rows = await fetch();
            ct.ThrowIfCancellationRequested();
            if (emptyUnknown && rows.Count == 0) Failed.Add(source);
            else Success.Add(source);
            return rows;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidDataException or System.Xml.XmlException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            Failed.Add(source);
            return [];
        }
    }
    public object Coverage(bool limited = false, DateOnly? observedFrom = null, DateOnly? observedTo = null) => new
    {
        status = Success.IsEmpty ? "unavailable" : !Failed.IsEmpty || Ignored.Length > 0 || limited ? "partial" : "available",
        requestedFrom = RequestedFrom,
        requestedTo = RequestedTo,
        effectiveFrom = observedFrom ?? From,
        effectiveTo = observedTo ?? To,
        timeZone = "UTC",
        accepted = Accepted,
        ignored = Ignored,
        successful = Success.Distinct().Order().ToArray(),
        unavailable = Failed.Distinct().Order().ToArray(),
        limited
    };
}
