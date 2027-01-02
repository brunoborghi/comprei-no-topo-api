using System.Text.RegularExpressions;

namespace CompreiNoTopo.Application.Analytics;

public enum ServerJob { AlertsEvaluate, SyncOfficial, SyncFundamentals, SyncInvestorFlow, PortfolioFundamentals, PortfolioMaintenance, WealthBackfill }

public enum NoticeKind { Price, Income }

/// Refused is every notice that reached no device of an account that has one.
public enum NoticeDelivery { Sent, NoDevice, Refused }

/// The events of the server, as the catalogue of the app defines them. A new one begins there.
public static class ProductEvents
{
    private const int MaxText = 100;

    // The same shape the app accepts.
    private static readonly Regex TickerShape = new(@"\A[A-Z0-9.\-=^]{1,20}\z");

    /// Null when what the owner wrote as the ticker is not one: free text does not go out.
    public static ProductEvent? NoticeSent(string account, NoticeKind kind, string ticker, NoticeDelivery result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        var code = ticker.Trim().ToUpperInvariant();
        return !TickerShape.IsMatch(code) ? null : new("notice_sent", account, new Dictionary<string, object>
        {
            ["kind"] = kind switch
            {
                NoticeKind.Price => "price",
                NoticeKind.Income => "income",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            },
            ["ticker"] = code,
            ["result"] = result switch
            {
                NoticeDelivery.Sent => "sent",
                NoticeDelivery.NoDevice => "no_device",
                NoticeDelivery.Refused => "refused",
                _ => throw new ArgumentOutOfRangeException(nameof(result))
            }
        });
    }

    public static ProductEvent JobCompleted(ServerJob job, TimeSpan duration, bool partial) => new("server_job_completed", null, new Dictionary<string, object>
    {
        ["job"] = Name(job),
        ["duration_ms"] = Milliseconds(duration),
        ["result"] = partial ? "partial" : "ok"
    });

    /// The type of the failure alone. Its message may have an address or a value.
    public static ProductEvent JobFailed(ServerJob job, Exception failure, TimeSpan duration)
    {
        var type = failure.GetType().Name;
        return new("server_job_failed", null, new Dictionary<string, object>
        {
            ["job"] = Name(job),
            ["failure"] = type.Length > MaxText ? type[..MaxText] : type,
            ["duration_ms"] = Milliseconds(duration)
        });
    }

    private static long Milliseconds(TimeSpan duration) => Math.Max(0, (long)duration.TotalMilliseconds);

    private static string Name(ServerJob job) => job switch
    {
        ServerJob.AlertsEvaluate => "alerts_evaluate",
        ServerJob.SyncOfficial => "sync_official",
        ServerJob.SyncFundamentals => "sync_fundamentals",
        ServerJob.SyncInvestorFlow => "sync_investor_flow",
        ServerJob.PortfolioFundamentals => "portfolio_fundamentals",
        ServerJob.PortfolioMaintenance => "portfolio_maintenance",
        ServerJob.WealthBackfill => "wealth_backfill",
        _ => throw new ArgumentOutOfRangeException(nameof(job))
    };
}
